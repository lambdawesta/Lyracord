using System;
using System.Threading;
using System.Threading.Tasks;
using DSharpPlus;

namespace Unicord.Universal.Services
{
    // One encoded recording belongs to the account, connection and chat that opened the microphone.
    // Only the explicit preview Send button can confirm it. A failed transfer allows a manual retry.
    internal sealed class VoiceMessageDraft
    {
        private readonly DiscordClient _client;
        private readonly ulong _accountId;
        private int _state;
        private const int Pending = 0, Sending = 1, Closed = 2;

        internal ulong ChannelId { get; }
        internal byte[] Ogg { get; }
        internal double Seconds { get; }
        internal string Waveform { get; }
        internal bool IsPending => Volatile.Read(ref _state) == Pending;

        internal VoiceMessageDraft(DiscordClient client, ulong accountId, ulong channelId, byte[] ogg, double seconds, string waveform)
        {
            _client = client;
            _accountId = accountId;
            ChannelId = channelId;
            Ogg = ogg;
            Seconds = seconds;
            Waveform = waveform;
        }

        internal bool Matches(DiscordClient current, ulong channelId)
            => ChannelId != 0 && ChannelId == channelId && _accountId != 0 &&
               ReferenceEquals(current, _client) && current?.CurrentUser?.Id == _accountId;

        internal void Discard() => Interlocked.Exchange(ref _state, Closed);

        internal async Task<bool> SendAsync(DiscordClient current, ulong channelId, Func<VoiceMessageDraft, Task> send)
        {
            if (!Matches(current, channelId) || Interlocked.CompareExchange(ref _state, Sending, Pending) != Pending)
                return false;
            try
            {
                await send(this);
                Discard();
                return true;
            }
            catch
            {
                // Leaving the chat while an upload is in flight must not revive the abandoned draft.
                Interlocked.CompareExchange(ref _state, Pending, Sending);
                throw;
            }
        }
    }
}
