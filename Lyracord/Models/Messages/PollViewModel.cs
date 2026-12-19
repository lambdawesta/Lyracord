using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DSharpPlus;
using DSharpPlus.Entities;
using Unicord.Universal.Services;
using Windows.UI.Xaml;

namespace Unicord.Universal.Models.Messages
{
    /// <summary>One answer of a poll: text, its share of the votes as a bar, and whether it is one of yours.</summary>
    public sealed class PollAnswerViewModel : ViewModelBase
    {
        private readonly PollViewModel _poll;

        internal PollAnswerViewModel(DiscordPollAnswer answer, PollViewModel poll)
            : base(poll)
        {
            _poll = poll;
            Id = answer.AnswerId;
            var media = answer.Media;
            var emoji = media?.Emoji;
            var unicode = emoji != null && emoji.Id == 0 ? emoji.Name : null;
            Label = string.IsNullOrEmpty(unicode) ? media?.Text ?? "" : unicode + "  " + (media?.Text ?? "");
            EmojiUrl = emoji != null && emoji.Id != 0 ? $"https://cdn.discordapp.com/emojis/{emoji.Id}.png?size=32" : null;
            VoteCommand = new RelayCommand(() => _poll.Vote(this));
        }

        public int Id { get; }
        public string Label { get; }
        public string EmojiUrl { get; }
        public bool HasEmojiImage => EmojiUrl != null;
        public ICommand VoteCommand { get; }

        public int Count { get; private set; }
        public bool MeVoted { get; private set; }
        public bool IsWinner { get; private set; }
        public string PercentText { get; private set; } = "";
        public GridLength BarWidth { get; private set; } = new GridLength(0, GridUnitType.Star);
        public GridLength RestWidth { get; private set; } = new GridLength(1, GridUnitType.Star);
        public Thickness Border => MeVoted ? new Thickness(2) : new Thickness(0);
        public Visibility CheckVisibility => MeVoted ? Visibility.Visible : Visibility.Collapsed;
        public double LabelOpacity => _poll.IsClosed && !IsWinner ? 0.75 : 1.0;

        internal void Set(int count, int total, bool meVoted, bool isWinner, bool showResults)
        {
            Count = count;
            MeVoted = meVoted;
            IsWinner = isWinner;
            var percent = total > 0 ? Math.Round(100.0 * count / total) : 0;
            PercentText = showResults ? $"{percent}%" : "";
            BarWidth = new GridLength(showResults ? percent : 0, GridUnitType.Star);
            RestWidth = new GridLength(showResults ? 100 - percent : 100, GridUnitType.Star);
            InvokePropertyChanged(nameof(Count));
            InvokePropertyChanged(nameof(MeVoted));
            InvokePropertyChanged(nameof(PercentText));
            InvokePropertyChanged(nameof(BarWidth));
            InvokePropertyChanged(nameof(RestWidth));
            InvokePropertyChanged(nameof(Border));
            InvokePropertyChanged(nameof(CheckVisibility));
            InvokePropertyChanged(nameof(LabelOpacity));
        }
    }

    /// <summary>
    /// A message's poll: question, answers with result bars, total votes and time left. Tapping an answer votes
    /// (tapping your vote again takes it back; multi-choice polls toggle). Votes are shown at once and kept in step
    /// with MESSAGE_POLL_VOTE_ADD / _REMOVE (own votes are not counted twice). Results show after you vote or when
    /// the poll is over, like the official client.
    /// </summary>
    public sealed class PollViewModel : ViewModelBase
    {
        private readonly MessageViewModel _message;
        private readonly Dictionary<int, int> _counts = new Dictionary<int, int>();
        private readonly HashSet<int> _mine = new HashSet<int>();
        private DateTimeOffset? _expiry;
        private bool _finalized;
        private bool _voting;

        internal PollViewModel(DiscordPoll poll, MessageViewModel message)
            : base(message)
        {
            _message = message;
            Question = poll.Question?.Text ?? "";
            AllowMultiselect = poll.AllowMultiselect;
            Answers = new ObservableCollection<PollAnswerViewModel>(poll.Answers.Select(a => new PollAnswerViewModel(a, this)));
            Load(poll);
            WeakReferenceMessenger.Default.Register<PollViewModel, PollVoteMessage>(this, (r, m) => r.OnVoteEvent(m));
        }

        public string Question { get; }
        public bool AllowMultiselect { get; }
        public ObservableCollection<PollAnswerViewModel> Answers { get; }
        public string Hint => Loc.T(AllowMultiselect ? "Poll_HintMany" : "Poll_HintOne");
        public string Footer { get; private set; } = "";

        public bool IsClosed => _finalized || (_expiry is DateTimeOffset end && end <= DateTimeOffset.UtcNow);

        /// <summary>Counts from Discord (message create or update, e.g. the final results).</summary>
        internal void Load(DiscordPoll poll)
        {
            _expiry = poll.Expiry;
            _finalized = poll.Results?.IsFinalized ?? false;
            _counts.Clear();
            _mine.Clear();
            foreach (var count in poll.Results?.AnswerCounts ?? new List<DiscordPollAnswerCount>())
            {
                _counts[count.Id] = count.Count;
                if (count.MeVoted)
                    _mine.Add(count.Id);
            }
            Refresh();
        }

        internal async void Vote(PollAnswerViewModel answer)
        {
            if (IsClosed || _voting)
                return;
            _voting = true;

            var before = new HashSet<int>(_mine);
            var after = new HashSet<int>(_mine);
            if (after.Contains(answer.Id))
                after.Remove(answer.Id);
            else
            {
                if (!AllowMultiselect)
                    after.Clear();
                after.Add(answer.Id);
            }

            Apply(before, after);
            try
            {
                var client = _message.Message.Discord as DiscordClient ?? DiscordManager.Discord;
                await client.VotePollAsync(_message.Message.ChannelId, _message.Message.Id, after);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Опрос: голос", ex);
                Apply(after, before); // back as it was
            }
            finally
            {
                _voting = false;
            }
        }

        private void Apply(HashSet<int> from, HashSet<int> to)
        {
            foreach (var id in from.Where(i => !to.Contains(i)))
                _counts[id] = Math.Max(0, Count(id) - 1);
            foreach (var id in to.Where(i => !from.Contains(i)))
                _counts[id] = Count(id) + 1;
            _mine.Clear();
            foreach (var id in to)
                _mine.Add(id);
            Refresh();
        }

        private int Count(int id) => _counts.TryGetValue(id, out var c) ? c : 0;

        private void OnVoteEvent(PollVoteMessage vote)
        {
            if (vote.MessageId != _message.Message.Id)
                return;
            syncContext.Post(o =>
            {
                var self = vote.UserId == (discord?.CurrentUser?.Id ?? DiscordManager.Discord?.CurrentUser?.Id);
                if (self)
                {
                    // our own vote is already shown; only take events that change something
                    if (vote.Added ? !_mine.Add(vote.AnswerId) : !_mine.Remove(vote.AnswerId))
                        return;
                }
                _counts[vote.AnswerId] = Math.Max(0, Count(vote.AnswerId) + (vote.Added ? 1 : -1));
                Refresh();
            }, null);
        }

        private void Refresh()
        {
            var total = _counts.Values.Sum();
            var closed = IsClosed;
            var showResults = closed || _mine.Count > 0;
            var max = _counts.Count == 0 ? 0 : _counts.Values.Max();
            foreach (var answer in Answers)
            {
                var count = Count(answer.Id);
                answer.Set(count, total, _mine.Contains(answer.Id), closed && max > 0 && count == max, showResults);
            }

            string when;
            if (closed)
                when = Loc.T("Poll_Closed");
            else if (_expiry is DateTimeOffset end)
            {
                var left = end - DateTimeOffset.UtcNow;
                when = left.TotalHours >= 24 ? Loc.F("Poll_LeftDays", (int)left.TotalDays)
                    : left.TotalMinutes >= 60 ? Loc.F("Poll_LeftHours", (int)left.TotalHours)
                    : Loc.F("Poll_LeftMinutes", Math.Max(1, (int)left.TotalMinutes));
            }
            else
                when = "";
            Footer = Loc.F("Poll_Votes", total) + (when.Length > 0 ? " · " + when : "");
            InvokePropertyChanged(nameof(Footer));
        }
    }
}
