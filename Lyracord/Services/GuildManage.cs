using System;
using System.Linq;
using DSharpPlus.Entities;

namespace Unicord.Universal.Services
{
    /// <summary>
    /// What the current user may manage on a server, by Discord's rules: the owner and administrators may do
    /// everything; otherwise the permission bits of their roles, and a role can be changed (given, edited, moved)
    /// only while it is below the user's highest role.
    /// </summary>
    internal static class GuildManage
    {
        public const ulong Administrator = 1UL << 3;
        public const ulong ViewAuditLog = 1UL << 7;
        public const ulong ManageRoles = 1UL << 28;

        public static bool IsOwner(DiscordGuild guild)
        {
            try { return guild != null && guild.IsOwner; }
            catch (Exception) { return false; }
        }

        /// <summary>All bits for the owner and for administrators.</summary>
        public static ulong MyPermissions(DiscordGuild guild)
        {
            if (guild == null)
                return 0;
            if (IsOwner(guild))
                return ulong.MaxValue;
            try
            {
                var member = guild.CurrentMember;
                if (member == null)
                    return 0;
                var bits = unchecked((ulong)(long)member.PermissionsIn(null));
                return (bits & Administrator) != 0 ? ulong.MaxValue : bits;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        public static bool Has(DiscordGuild guild, ulong permission)
            => (MyPermissions(guild) & permission) == permission;

        /// <summary>Position of the user's highest role (0 = only @everyone).</summary>
        public static int MyTopPosition(DiscordGuild guild)
        {
            if (IsOwner(guild))
                return int.MaxValue;
            try
            {
                var roles = guild?.CurrentMember?.Roles?.ToList();
                return roles == null || roles.Count == 0 ? 0 : roles.Max(r => r.Position);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        public static bool IsEveryone(DiscordGuild guild, DiscordRole role)
            => guild != null && role != null && role.Id == guild.Id;

        /// <summary>The user may edit, move, give or take this role.</summary>
        public static bool CanEditRole(DiscordGuild guild, DiscordRole role)
            => role != null && Has(guild, ManageRoles) && (IsOwner(guild) || role.Position < MyTopPosition(guild));

        /// <summary>Roles of the server the user may give to people: below theirs, not @everyone, not a bot's own.</summary>
        public static bool CanAssignRole(DiscordGuild guild, DiscordRole role)
            => CanEditRole(guild, role) && !IsEveryone(guild, role) && !role.IsManaged;

        public static bool CanManageMemberRoles(DiscordMember member)
        {
            var guild = member?.Guild;
            if (guild == null || !Has(guild, ManageRoles))
                return false;
            try { return guild.Roles.Values.Any(r => CanAssignRole(guild, r)); }
            catch (Exception) { return false; }
        }
    }
}
