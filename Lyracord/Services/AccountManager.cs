using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using Newtonsoft.Json;
using Windows.Security.Credentials;

namespace Unicord.Universal.Services
{
    internal sealed class SavedAccountInfo
    {
        public ulong UserId { get; set; }
        public string DisplayName { get; set; }
        public string Username { get; set; }
        public string AvatarUrl { get; set; }
        public long LastUsedUnixSeconds { get; set; }
    }

    /// <summary>
    /// Stores multiple Discord account tokens in a dedicated PasswordVault resource (Lyracord_SavedAccounts_v1)
    /// separate from Constants.TOKEN_IDENTIFIER so signing in, switching, or resetting the active credential never
    /// wipes saved accounts.
    /// </summary>
    internal static class AccountManager
    {
        private const string VaultResource = "Lyracord_SavedAccounts_v1";
        private const string MetadataSettingsKey = "SavedAccounts_v1";
        private const string ActiveAccountIdKey = "ActiveAccountId_v1";

        private static readonly object _sync = new object();

        public static ulong ActiveAccountId
        {
            get
            {
                try { return App.LocalSettings.Read(ActiveAccountIdKey, 0ul); }
                catch (Exception) { return 0ul; }
            }
            set
            {
                try { App.LocalSettings.Save(ActiveAccountIdKey, value); }
                catch (Exception) { }
            }
        }

        public static void RecordActiveAccount(DiscordUser user, string token)
        {
            if (user == null || user.Id == 0 || string.IsNullOrWhiteSpace(token))
                return;

            SaveCredential(user.Id, token);

            lock (_sync)
            {
                var list = LoadMetadataLocked();
                var entry = list.FirstOrDefault(a => a.UserId == user.Id);
                if (entry == null)
                {
                    entry = new SavedAccountInfo { UserId = user.Id };
                    list.Add(entry);
                }

                entry.DisplayName = !string.IsNullOrWhiteSpace(user.GlobalName)
                    ? user.GlobalName
                    : (!string.IsNullOrWhiteSpace(user.Username) ? user.Username : user.Id.ToString(CultureInfo.InvariantCulture));
                entry.Username = user.Username ?? "";
                entry.AvatarUrl = user.GetAvatarUrl(ImageFormat.Png, 128);
                entry.LastUsedUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                SaveMetadataLocked(list);
            }

            ActiveAccountId = user.Id;
        }

        public static void UpdateActiveToken(DiscordUser user, string newToken)
        {
            if (string.IsNullOrWhiteSpace(newToken))
                return;

            if (user != null && user.Id != 0)
            {
                RecordActiveAccount(user, newToken);
                return;
            }

            var uid = ActiveAccountId;
            if (uid != 0)
                SaveCredential(uid, newToken);
        }

        public static List<SavedAccountInfo> GetSavedAccounts()
        {
            try
            {
                var curUser = DiscordManager.Discord?.CurrentUser;
                if (curUser != null && curUser.Id != 0 && DiscordManager.TryGetToken(out var activeToken) && !string.IsNullOrWhiteSpace(activeToken))
                {
                    if (!TryGetToken(curUser.Id, out _))
                        RecordActiveAccount(curUser, activeToken);
                }
            }
            catch (Exception) { }

            List<SavedAccountInfo> valid;
            lock (_sync)
            {
                var list = LoadMetadataLocked();
                valid = list.Where(a => a != null && a.UserId != 0 && TryGetToken(a.UserId, out _)).ToList();
                if (valid.Count != list.Count)
                    SaveMetadataLocked(valid);
            }

            var currentId = DiscordManager.Discord?.CurrentUser?.Id ?? ActiveAccountId;
            return valid
                .OrderByDescending(a => a.UserId == currentId ? 1 : 0)
                .ThenByDescending(a => a.LastUsedUnixSeconds)
                .ToList();
        }

        public static bool TryGetToken(ulong userId, out string token)
        {
            token = null;
            if (userId == 0)
                return false;

            try
            {
                var vault = new PasswordVault();
                var cred = vault.Retrieve(VaultResource, userId.ToString(CultureInfo.InvariantCulture));
                if (cred != null)
                {
                    cred.RetrievePassword();
                    if (!string.IsNullOrWhiteSpace(cred.Password))
                    {
                        token = cred.Password;
                        return true;
                    }
                }
            }
            catch (Exception) { }

            return false;
        }

        public static void RemoveSavedAccount(ulong userId)
        {
            if (userId == 0)
                return;

            RemoveCredential(userId);
            Models.ChannelDrafts.DeleteForAccount(userId);
            MessageBookmarks.DeleteForAccount(userId);
            ChatLibrary.DeleteForAccount(userId);

            lock (_sync)
            {
                var list = LoadMetadataLocked();
                if (list.RemoveAll(a => a == null || a.UserId == userId) > 0)
                    SaveMetadataLocked(list);
            }

            if (ActiveAccountId == userId)
                ActiveAccountId = 0;
        }

        public static void RemoveActiveAccount()
        {
            var uid = DiscordManager.Discord?.CurrentUser?.Id ?? ActiveAccountId;
            if (uid != 0)
                RemoveSavedAccount(uid);
        }

        public static async Task<bool> SwitchToAccountAsync(ulong userId)
        {
            if (!TryGetToken(userId, out var token))
            {
                RemoveSavedAccount(userId);
                return false;
            }

            lock (_sync)
            {
                var list = LoadMetadataLocked();
                var entry = list.FirstOrDefault(a => a.UserId == userId);
                if (entry != null)
                {
                    entry.LastUsedUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    SaveMetadataLocked(list);
                }
            }

            await App.SwitchAccountSessionAsync(token, userId);
            return true;
        }

        public static Task BeginAddAccountAsync()
            => App.SwitchAccountSessionAsync(null, 0);

        private static void SaveCredential(ulong userId, string token)
        {
            var key = userId.ToString(CultureInfo.InvariantCulture);
            var vault = new PasswordVault();
            try
            {
                var old = vault.Retrieve(VaultResource, key);
                if (old != null)
                    vault.Remove(old);
            }
            catch (Exception) { }

            try
            {
                vault.Add(new PasswordCredential(VaultResource, key, token));
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Аккаунты: сохранение в хранилище", ex);
            }
        }

        private static void RemoveCredential(ulong userId)
        {
            var key = userId.ToString(CultureInfo.InvariantCulture);
            try
            {
                var vault = new PasswordVault();
                var cred = vault.Retrieve(VaultResource, key);
                if (cred != null)
                    vault.Remove(cred);
            }
            catch (Exception) { }
        }

        private static List<SavedAccountInfo> LoadMetadataLocked()
        {
            try
            {
                var raw = App.LocalSettings.Read(MetadataSettingsKey, "");
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    var parsed = JsonConvert.DeserializeObject<List<SavedAccountInfo>>(raw);
                    if (parsed != null)
                        return parsed;
                }
            }
            catch (Exception) { }

            return new List<SavedAccountInfo>();
        }

        private static void SaveMetadataLocked(List<SavedAccountInfo> list)
        {
            try
            {
                var raw = list != null && list.Count > 0 ? JsonConvert.SerializeObject(list) : "";
                App.LocalSettings.Save(MetadataSettingsKey, raw);
            }
            catch (Exception) { }
        }
    }
}
