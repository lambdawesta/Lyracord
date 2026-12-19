using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using DSharpPlus.Entities;
using DSharpPlus.EventArgs;
using CommunityToolkit.Mvvm.Messaging;
using Unicord.Universal.Commands;
using Unicord.Universal.Commands.Members;
using Unicord.Universal.Commands.Users;
using Unicord.Universal.Extensions;
using Unicord.Universal.Models.Guild;
using Unicord.Universal.Utilities;
using Windows.UI.Xaml;

namespace Unicord.Universal.Models.User
{
    public class UserViewModel : ViewModelBase, IEquatable<UserViewModel>, IEquatable<DiscordUser>, ISnowflake
    {
        private DiscordUser _userCache;

        protected ulong id;
        protected ulong? guildId;

        private PresenceViewModel _presenceVmCache;
        private List<GuildViewModel> _mutualGuilds;
        private List<RoleViewModel> _rolesCache;
        private ICommand _kickCommand;
        private ICommand _banCommand;
        private ICommand _changeNicknameCommand;
        private ICommand _messageCommand;
        private ICommand _openOverlayCommand;

        internal UserViewModel(DiscordUser user, ulong? guildId, ViewModelBase parent = null)
            : this(user.Id, (user as DiscordMember)?.Guild.Id ?? guildId, parent)
        {
            _userCache = user;
        }

        internal UserViewModel(ulong user, ulong? guildId, ViewModelBase parent = null)
            : base(parent)
        {
            id = user;
            this.guildId = guildId;
            WeakReferenceMessenger.Default.Register(this,
                            (MessageHandler<UserViewModel, Messaging.DiscordEventMessage<UserUpdateEventArgs>>)((t, e) => t.OnUserUpdate(e.Event)));
            WeakReferenceMessenger.Default.Register(this,
                            (MessageHandler<UserViewModel, Messaging.DiscordEventMessage<PresenceUpdateEventArgs>>)((t, e) => t.OnPresenceUpdate(e.Event)));

            if (this.guildId != null)
            {
                WeakReferenceMessenger.Default.Register(this,
                                    (MessageHandler<UserViewModel, Messaging.DiscordEventMessage<GuildMemberUpdateEventArgs>>)((t, e) => t.OnGuildMemberUpdate(e.Event)));
                WeakReferenceMessenger.Default.Register(this,
                                    (MessageHandler<UserViewModel, Messaging.DiscordEventMessage<GuildMembersChunkEventArgs>>)((t, e) => t.OnGuildMemberChunk(e.Event)));
            }
        }

        public ulong Id
            => id;

        public DiscordUser User
            => discord.TryGetCachedUser(Id, out var user) && !string.IsNullOrWhiteSpace(user.Username) ? user : _userCache;

        public DiscordMember Member
        {
            get
            {
                if (guildId == null) return null;

                if (!discord.TryGetCachedGuild(guildId.Value, out var guild))
                    throw new InvalidOperationException();

                return guild.Members.TryGetValue(Id, out var member) ? member : (_userCache as DiscordMember);
            }
        }

        public GuildViewModel Guild
            => guildId != null ? new GuildViewModel(guildId.Value, this) : null;

        public bool IsMember
            => Member != null;

        public string DisplayName
            => Member != null && !string.IsNullOrWhiteSpace(Member.Nickname) 
            ? Member.Nickname
            : (User?.GlobalName ?? User?.Username);

        public string Nickname
            => Member?.Nickname;
        public string GlobalName
            => User.GlobalName;
        public string Username
            => User.Username;

        public string AvatarUrl
            => Services.ImageDiskCache.Resolve((Member as DiscordUser)?.GetAvatarUrl(64) ?? User.GetAvatarUrl(64));

        public string Mention
            => User.Mention;

        public bool IsCurrent
            => User.Id == discord.CurrentUser.Id;

        public bool IsBot
            => User.IsBot;

        public string GuildTag
            => User?.PrimaryGuild is { HasTag: true } pg ? pg.Tag : null;

        public Visibility GuildTagVisibility
            => User?.PrimaryGuild?.HasTag == true ? Visibility.Visible : Visibility.Collapsed;

        public string GuildTagBadgeUrl
            => User?.PrimaryGuild is { HasTag: true, BadgeUrl: var url } && !string.IsNullOrEmpty(url)
                ? Services.ImageDiskCache.Resolve(url)
                : null;

        public Visibility GuildTagBadgeVisibility
            => User?.PrimaryGuild is { HasTag: true, BadgeUrl: var url } && !string.IsNullOrEmpty(url)
                ? Visibility.Visible
                : Visibility.Collapsed;

        public DiscordColor Color
            => Member?.Color ?? default;

        // ---- cosmetics (static: decorations as their first frame, name styles as colours / gradient)

        /// <summary>Static image of the avatar decoration (cached on disk), or null.</summary>
        public string AvatarDecorationUrl
        {
            get
            {
                var url = User?.AvatarDecoration?.GetStaticUrl(96);
                return url == null ? null : Services.ImageDiskCache.Resolve(url);
            }
        }

        public bool HasAvatarDecoration
            => !string.IsNullOrEmpty(User?.AvatarDecoration?.Asset);

        private Windows.UI.Xaml.Media.Brush _nameStyleBrush;

        /// <summary>
        /// What the name is painted with: the role colour when the member has one (as before, through the contrast
        /// adjustment of ColourBrushConverter), otherwise the colours of the user's display name style (one colour or a
        /// horizontal gradient), otherwise the default text colour.
        /// </summary>
        public object NameColor
        {
            get
            {
                var role = Color;
                if (role.Value != 0)
                    return role;
                return NameStyleBrush() ?? (object)role;
            }
        }

        private Windows.UI.Xaml.Media.Brush NameStyleBrush()
        {
            var colors = User?.DisplayNameStyles?.Colors;
            if (colors == null || colors.Count == 0)
                return null;
            if (_nameStyleBrush != null)
                return _nameStyleBrush;

            static Windows.UI.Color Rgb(int v)
                => Windows.UI.Color.FromArgb(255, (byte)(v >> 16), (byte)(v >> 8), (byte)v);

            if (colors.Count == 1)
            {
                _nameStyleBrush = new Windows.UI.Xaml.Media.SolidColorBrush(Rgb(colors[0]));
            }
            else
            {
                var gradient = new Windows.UI.Xaml.Media.LinearGradientBrush
                {
                    StartPoint = new Windows.Foundation.Point(0, 0.5),
                    EndPoint = new Windows.Foundation.Point(1, 0.5),
                };
                for (var i = 0; i < colors.Count; i++)
                    gradient.GradientStops.Add(new Windows.UI.Xaml.Media.GradientStop { Color = Rgb(colors[i]), Offset = i / (double)(colors.Count - 1) });
                _nameStyleBrush = gradient;
            }
            return _nameStyleBrush;
        }

        private void NotifyCosmeticsChanged()
        {
            _nameStyleBrush = null;
            InvokePropertyChanged(nameof(NameColor));
            InvokePropertyChanged(nameof(AvatarDecorationUrl));
            InvokePropertyChanged(nameof(HasAvatarDecoration));
        }

        public PresenceViewModel Presence
            => _presenceVmCache ??= new(User, this);

        public ICommand KickCommand
            => _kickCommand ??= guildId != null ? new KickCommand(this) : NullCommand.Instance;
        public ICommand BanCommand
            => _banCommand ??= guildId != null ? new BanCommand(this) : NullCommand.Instance;
        public ICommand ChangeNicknameCommand
            => _changeNicknameCommand ??= guildId != null ? new ChangeNicknameCommand(this) : NullCommand.Instance;
        private ICommand _rolesCommand;
        public ICommand RolesCommand
            => _rolesCommand ??= guildId != null ? new RolesCommand(this) : NullCommand.Instance;
        public Visibility RolesVisibility
            => RolesCommand?.CanExecute(null) == true ? Visibility.Visible : Visibility.Collapsed;
        public string RolesMenuText
            => Services.Loc.T("MsgMenu_Roles");
        public ICommand MessageCommand
            => _messageCommand ??= new SendMessageCommand(this);
        public ICommand OpenOverlayCommand
            => _openOverlayCommand ??= new ShowUserOverlayCommand(this);

        public Visibility KickVisibility
            => KickCommand?.CanExecute(null) == true ? Visibility.Visible : Visibility.Collapsed;
        public Visibility BanVisibility
            => BanCommand?.CanExecute(null) == true ? Visibility.Visible : Visibility.Collapsed;

        public DateTimeOffset JoinedAt
            => Member?.JoinedAt ?? default;

        /// <summary>When the Discord account was made: the time inside its ID (a snowflake), as a long date.</summary>
        public string MemberSinceText
        {
            get
            {
                var created = DateTimeOffset.FromUnixTimeMilliseconds((long)(Id >> 22) + 1420070400000L);
                return created.ToLocalTime().ToString("D", System.Globalization.CultureInfo.CurrentUICulture);
            }
        }

        public List<GuildViewModel> MutualGuilds
        {
            get
            {
                if (this._mutualGuilds != null)
                    return this._mutualGuilds;

                var orderedGuilds = EmojiUtilities.GetOrderedGuildsList();
                _mutualGuilds ??= discord.Guilds.Values.Where(g => g.Members.ContainsKey(this.id))
                    .OrderBy(g => orderedGuilds.IndexOf(g.Id))
                    .Select(g => new GuildViewModel(g.Id, this))
                    .ToList();

                return _mutualGuilds;
            }
        }

        public List<RoleViewModel> Roles
            => Member != null ?
                _rolesCache ??= Member.Roles.Select(r => new RoleViewModel(r, this)).ToList() : null;

        private void OnGuildMemberUpdate(GuildMemberUpdateEventArgs e)
        {
            var member = Member;
            if (member == null || e.Member.Id != member.Id || e.Guild.Id != member.Guild.Id)
                return;

            InvokePropertyChanged(nameof(DisplayName));

            if (!e.RolesBefore.SequenceEqual(e.RolesAfter))
            {
                InvokePropertyChanged(nameof(Color));
                InvokePropertyChanged(nameof(NameColor));
            }

            NotifyGuildTagChanged();
        }

        private void OnGuildMemberChunk(GuildMembersChunkEventArgs e)
        {
            if (Member == null || e.Guild.Id != Member.Guild.Id)
                return;

            if (e.Members.TryGetValue(Member.Id, out var member))
            {
                InvokePropertyChanged(nameof(DisplayName));
                InvokePropertyChanged(nameof(Color));
                InvokePropertyChanged(nameof(NameColor));
                NotifyGuildTagChanged();
            }
        }

        private void OnUserUpdate(UserUpdateEventArgs e)
        {
            if (User == null || e.UserAfter.Id != User.Id)
                return;

            InvokePropertyChanged(nameof(DisplayName));

            if (e.UserAfter.AvatarHash != e.UserBefore.AvatarHash)
                InvokePropertyChanged(nameof(AvatarUrl));

            NotifyCosmeticsChanged();

            if (!Equals(e.UserAfter.PrimaryGuild, e.UserBefore.PrimaryGuild))
                NotifyGuildTagChanged();
        }

        private void NotifyGuildTagChanged()
        {
            InvokePropertyChanged(nameof(GuildTag));
            InvokePropertyChanged(nameof(GuildTagVisibility));
            InvokePropertyChanged(nameof(GuildTagBadgeUrl));
            InvokePropertyChanged(nameof(GuildTagBadgeVisibility));
        }

        private void OnPresenceUpdate(PresenceUpdateEventArgs e)
        {
            if (User == null || e.User.Id != User.Id || _presenceVmCache == null)
                return;

            _presenceVmCache.OnPresenceUpdated();
            InvokePropertyChanged(nameof(Presence));
        }

        public bool Equals(UserViewModel other)
        {
            return Equals(other.User);
        }

        public bool Equals(DiscordUser other)
        {
            return ((IEquatable<DiscordUser>)User).Equals(other);
        }
    }
}
