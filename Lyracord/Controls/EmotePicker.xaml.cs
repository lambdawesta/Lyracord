using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using Newtonsoft.Json;
using Unicord.Universal.Extensions;
using Unicord.Universal.Models.Channels;
using Unicord.Universal.Models.Emoji;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.System;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Data;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Controls
{
    public sealed partial class EmotePicker : UserControl
    {
        private static class FavoriteGifsStore
        {
            private const string LegacySettingsKey = "FavoriteGifs_v1";
            private const string FileName = "favorite_gifs.json";
            private const int MaxItems = 60;
            private static readonly object _sync = new object();
            private static List<DiscordGifItem> _items;

            private static void EnsureLoadedLocked()
            {
                if (_items != null)
                    return;

                _items = new List<DiscordGifItem>();
                try
                {
                    var raw = JsonFileStore.ReadWithLegacySetting(FileName, LegacySettingsKey);
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        var parsed = JsonConvert.DeserializeObject<List<DiscordGifItem>>(raw);
                        if (parsed != null)
                        {
                            foreach (var item in parsed)
                            {
                                if (item != null && !string.IsNullOrWhiteSpace(item.SendUrl))
                                    _items.Add(item);
                            }
                        }
                    }
                }
                catch { }
            }

            private static string KeyOf(DiscordGifItem gif)
                => !string.IsNullOrWhiteSpace(gif?.Id) ? gif.Id : (gif?.SendUrl ?? "");

            public static List<DiscordGifItem> GetAll()
            {
                lock (_sync)
                {
                    EnsureLoadedLocked();
                    return new List<DiscordGifItem>(_items);
                }
            }

            public static int Count
            {
                get
                {
                    lock (_sync)
                    {
                        EnsureLoadedLocked();
                        return _items.Count;
                    }
                }
            }

            public static bool Contains(DiscordGifItem gif)
            {
                if (gif == null)
                    return false;
                var key = KeyOf(gif);
                lock (_sync)
                {
                    EnsureLoadedLocked();
                    return _items.Any(g => string.Equals(KeyOf(g), key, StringComparison.Ordinal));
                }
            }

            public static bool Toggle(DiscordGifItem gif)
            {
                if (gif == null || string.IsNullOrWhiteSpace(gif.SendUrl))
                    return false;

                var key = KeyOf(gif);
                bool added;
                string json = null;

                lock (_sync)
                {
                    EnsureLoadedLocked();
                    var idx = _items.FindIndex(g => string.Equals(KeyOf(g), key, StringComparison.Ordinal));
                    if (idx >= 0)
                    {
                        _items.RemoveAt(idx);
                        added = false;
                    }
                    else
                    {
                        _items.Insert(0, gif);
                        if (_items.Count > MaxItems)
                            _items.RemoveRange(MaxItems, _items.Count - MaxItems);
                        added = true;
                    }

                    try { json = _items.Count > 0 ? JsonConvert.SerializeObject(_items) : ""; }
                    catch { }
                }

                if (json != null)
                {
                    JsonFileStore.Write(FileName, json);
                }

                return added;
            }
        }

        private static IReadOnlyList<DiscordGifItem> _cachedTrending;
        private static DateTimeOffset _cachedTrendingAt;
        private static IReadOnlyList<DiscordMessageStickerPack> _cachedStandardPacks;

        private ulong _prevChannelId;
        private string _prevSearch;
        private DispatcherTimer _searchTimer;
        private DispatcherTimer _gifSearchTimer;
        private DispatcherTimer _stickerSearchTimer;

        private int _activeTab; // 0 = Emoji, 1 = GIF, 2 = Stickers
        private bool _gifFavoritesMode;
        private bool _gifLoadedOnce;
        private int _gifSearchSeq;
        private IReadOnlyList<DiscordGifItem> _currentGifs = Array.Empty<DiscordGifItem>();

        private bool _stickersLoading;

        public CollectionViewSource Source { get; } = new CollectionViewSource() { IsSourceGrouped = true };
        public event EventHandler<EmojiViewModel> EmojiPicked;
        public event EventHandler<DiscordGifItem> GifPicked;
        public event EventHandler<DiscordMessageSticker> StickerPicked;

        public DiscordChannel Channel
        {
            get => (DiscordChannel)GetValue(ChannelProperty);
            set => SetValue(ChannelProperty, value);
        }

        public static readonly DependencyProperty ChannelProperty =
            DependencyProperty.Register("Channel", typeof(DiscordChannel), typeof(EmotePicker), new PropertyMetadata(null));

        public bool ShowMediaTabs
        {
            get => (bool)GetValue(ShowMediaTabsProperty);
            set => SetValue(ShowMediaTabsProperty, value);
        }

        public static readonly DependencyProperty ShowMediaTabsProperty =
            DependencyProperty.Register("ShowMediaTabs", typeof(bool), typeof(EmotePicker), new PropertyMetadata(false, OnShowMediaTabsChanged));

        private static void OnShowMediaTabsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is EmotePicker picker)
                picker.UpdateTabBarVisibility();
        }

        public EmotePicker()
        {
            InitializeComponent();
            StickerViewport.ViewChanged += (_, e) => { if (!e.IsIntermediate) RefreshStickerPreviews(); };
            StickerViewport.SizeChanged += (_, __) => RefreshStickerPreviews();
            UpdateTabBarVisibility();
            UpdateLocalizedLabels();
        }

        private void UpdateTabBarVisibility()
        {
            if (TabBar == null)
                return;

            TabBar.Visibility = ShowMediaTabs ? Visibility.Visible : Visibility.Collapsed;
            if (!ShowMediaTabs && _activeTab != 0)
                SwitchTab(0);
        }

        private void UpdateLocalizedLabels()
        {
            EmojiTabButton.Content = Loc.T("Picker_TabEmoji");
            GifTabButton.Content = Loc.T("Picker_TabGif");
            StickerTabButton.Content = Loc.T("Picker_TabStickers");
            GifSearchBox.PlaceholderText = Loc.T("Picker_GifSearch");
            StickerSearchBox.PlaceholderText = Loc.T("Picker_StickerSearch");
            UpdateGifFilterButtons();
        }

        private void UpdateGifFilterButtons()
        {
            var accent = (Brush)Application.Current.Resources["SystemControlBackgroundAccentBrush"];
            var subtle = (Brush)Application.Current.Resources["SystemControlBackgroundBaseLowBrush"];
            var fgDefault = (Brush)Application.Current.Resources["SystemControlForegroundBaseHighBrush"];
            var white = new SolidColorBrush(Colors.White);

            GifTrendingButton.Content = Loc.T("Picker_GifTrending");
            var favCount = FavoriteGifsStore.Count;
            GifFavoritesButton.Content = favCount > 0
                ? $"{Loc.T("Picker_GifFavorites")} ({favCount})"
                : Loc.T("Picker_GifFavorites");

            GifTrendingButton.Background = _gifFavoritesMode ? subtle : accent;
            GifTrendingButton.Foreground = _gifFavoritesMode ? fgDefault : white;
            GifFavoritesButton.Background = _gifFavoritesMode ? accent : subtle;
            GifFavoritesButton.Foreground = _gifFavoritesMode ? white : fgDefault;
        }

        private void SwitchTab(int tab)
        {
            if (!ShowMediaTabs)
                tab = 0;

            _activeTab = tab;

            EmojiPanel.Visibility = tab == 0 ? Visibility.Visible : Visibility.Collapsed;
            GifPanel.Visibility = tab == 1 ? Visibility.Visible : Visibility.Collapsed;
            StickerPanel.Visibility = tab == 2 ? Visibility.Visible : Visibility.Collapsed;

            EmojiTabIndicator.Visibility = tab == 0 ? Visibility.Visible : Visibility.Collapsed;
            GifTabIndicator.Visibility = tab == 1 ? Visibility.Visible : Visibility.Collapsed;
            StickerTabIndicator.Visibility = tab == 2 ? Visibility.Visible : Visibility.Collapsed;

            EmojiTabButton.Opacity = tab == 0 ? 1.0 : 0.65;
            EmojiTabButton.FontWeight = tab == 0 ? FontWeights.SemiBold : FontWeights.Normal;
            GifTabButton.Opacity = tab == 1 ? 1.0 : 0.65;
            GifTabButton.FontWeight = tab == 1 ? FontWeights.SemiBold : FontWeights.Normal;
            StickerTabButton.Opacity = tab == 2 ? 1.0 : 0.65;
            StickerTabButton.FontWeight = tab == 2 ? FontWeights.SemiBold : FontWeights.Normal;

            if (tab == 0)
            {
                Load();
            }
            else if (tab == 1)
            {
                UpdateGifFilterButtons();
                if (_gifLoadedOnce && GifGridHost.Children.Count == 0)
                    RenderGifGrid(_gifFavoritesMode ? FavoriteGifsStore.GetAll() : _currentGifs);
                else if (!_gifLoadedOnce)
                    _ = LoadGifsAsync();
            }
            else if (tab == 2)
            {
                _ = LoadStickersAsync();
            }
        }

        private void EmojiTab_Click(object sender, RoutedEventArgs e) => SwitchTab(0);
        private void GifTab_Click(object sender, RoutedEventArgs e) => SwitchTab(1);
        private void StickerTab_Click(object sender, RoutedEventArgs e) => SwitchTab(2);

        public void Load(bool force = false)
        {
            try
            {
                if (Channel == null)
                    return;

                var search = searchBox.Text ?? string.Empty;
                if (!force && _prevChannelId == Channel.Id && string.Equals(_prevSearch, search, StringComparison.Ordinal) && Source.Source != null)
                    return;

                _prevChannelId = Channel.Id;
                _prevSearch = search;
                Source.Source = EmojiUtilities.GetEmoji(new ChannelViewModel(Channel.Id, true), search);
            }
            catch { }
        }

        public void Unload()
        {
            _searchTimer?.Stop();
            _gifSearchTimer?.Stop();
            _stickerSearchTimer?.Stop();
            GifGridHost?.Children.Clear();
            ClearStickerSections();
        }

        private void EmojiView_ItemClick(object sender, ItemClickEventArgs e)
        {
            EmojiPicked?.Invoke(this, (EmojiViewModel)e.ClickedItem);
        }

        private void TextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(searchBox.Text) || searchBox.Text.Length > 2)
            {
                if (_searchTimer == null)
                {
                    _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
                    _searchTimer.Tick += (_, __) =>
                    {
                        _searchTimer.Stop();
                        Load();
                    };
                }

                _searchTimer.Stop();
                _searchTimer.Start();
            }
        }

        private void Button_Click(object sender, RoutedEventArgs e)
        {
            InputPane.GetForCurrentView()?.TryHide();

            _searchTimer?.Stop();
            Load(force: true);
        }

        private void UserControl_Loaded(object sender, RoutedEventArgs e)
        {
            UpdateTabBarVisibility();
            UpdateLocalizedLabels();
            if (_activeTab == 0)
                Load();
            else if (_activeTab == 1)
            {
                if (_gifLoadedOnce && GifGridHost.Children.Count == 0)
                    RenderGifGrid(_gifFavoritesMode ? FavoriteGifsStore.GetAll() : _currentGifs);
                else if (!_gifLoadedOnce)
                    _ = LoadGifsAsync();
            }
            else if (_activeTab == 2)
                _ = LoadStickersAsync();
        }

        private void UserControl_Unloaded(object sender, RoutedEventArgs e)
        {
            Unload();
        }

        #region GIFs Tab

        private void GifSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_gifFavoritesMode)
                RenderGifGrid(_currentGifs);

            if (_gifSearchTimer == null)
            {
                _gifSearchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
                _gifSearchTimer.Tick += (_, __) =>
                {
                    _gifSearchTimer.Stop();
                    if (!_gifFavoritesMode || !string.IsNullOrWhiteSpace(GifSearchBox.Text))
                    {
                        _gifFavoritesMode = false;
                        UpdateGifFilterButtons();
                        _ = LoadGifsAsync();
                    }
                };
            }

            _gifSearchTimer.Stop();
            _gifSearchTimer.Start();
        }

        private void GifSearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                _gifSearchTimer?.Stop();
                _gifFavoritesMode = false;
                UpdateGifFilterButtons();
                _ = LoadGifsAsync();
            }
        }

        private void GifSearchButton_Click(object sender, RoutedEventArgs e)
        {
            InputPane.GetForCurrentView()?.TryHide();
            _gifSearchTimer?.Stop();
            _gifFavoritesMode = false;
            UpdateGifFilterButtons();
            _ = LoadGifsAsync();
        }

        private void GifTrending_Click(object sender, RoutedEventArgs e)
        {
            _gifFavoritesMode = false;
            UpdateGifFilterButtons();
            _ = LoadGifsAsync();
        }

        private void GifFavorites_Click(object sender, RoutedEventArgs e)
        {
            _gifFavoritesMode = true;
            UpdateGifFilterButtons();
            _currentGifs = FavoriteGifsStore.GetAll();
            GifProgress.IsActive = false;
            GifProgress.Visibility = Visibility.Collapsed;
            RenderGifGrid(_currentGifs);
        }

        private async Task LoadGifsAsync()
        {
            var seq = ++_gifSearchSeq;
            var query = GifSearchBox.Text?.Trim() ?? "";

            if (_gifFavoritesMode && string.IsNullOrEmpty(query))
            {
                _currentGifs = FavoriteGifsStore.GetAll();
                RenderGifGrid(_currentGifs);
                return;
            }

            if (string.IsNullOrEmpty(query)
                && _cachedTrending != null
                && (DateTimeOffset.UtcNow - _cachedTrendingAt) < TimeSpan.FromMinutes(10))
            {
                _gifLoadedOnce = true;
                _currentGifs = _cachedTrending;
                RenderGifGrid(_currentGifs);
                return;
            }

            var client = Channel?.Discord as DiscordClient ?? DiscordManager.Discord;
            if (client == null)
                return;

            GifGridHost.Children.Clear();
            GifStatusText.Visibility = Visibility.Collapsed;
            GifProgress.IsActive = true;
            GifProgress.Visibility = Visibility.Visible;

            try
            {
                IReadOnlyList<DiscordGifItem> results;
                if (string.IsNullOrEmpty(query))
                {
                    results = await client.GetTrendingGifsAsync(null, 24);
                    _cachedTrending = results;
                    _cachedTrendingAt = DateTimeOffset.UtcNow;
                }
                else
                {
                    results = await client.SearchGifsAsync(query, null, 24);
                }

                if (seq != _gifSearchSeq)
                    return;

                _gifLoadedOnce = true;
                _currentGifs = results ?? Array.Empty<DiscordGifItem>();
                RenderGifGrid(_currentGifs);
            }
            catch (Exception ex)
            {
                if (seq != _gifSearchSeq)
                    return;

                if (ex is DSharpPlus.Exceptions.BadRequestException bre)
                    VoiceDiagnostics.Log($"Пикер GIF (400): {bre.JsonMessage ?? bre.WebResponse?.Response ?? bre.Message}");
                else
                    VoiceDiagnostics.Log("Пикер GIF", ex);
                GifGridHost.Children.Clear();
                GifStatusText.Text = Loc.T("Picker_GifFailed");
                GifStatusText.Visibility = Visibility.Visible;
            }
            finally
            {
                if (seq == _gifSearchSeq)
                {
                    GifProgress.IsActive = false;
                    GifProgress.Visibility = Visibility.Collapsed;
                }
            }
        }

        private void RenderGifGrid(IReadOnlyList<DiscordGifItem> source)
        {
            GifGridHost.Children.Clear();
            GifStatusText.Visibility = Visibility.Collapsed;

            IEnumerable<DiscordGifItem> items = source ?? Array.Empty<DiscordGifItem>();
            if (_gifFavoritesMode && !string.IsNullOrWhiteSpace(GifSearchBox.Text))
            {
                var q = GifSearchBox.Text.Trim();
                items = items.Where(g => !string.IsNullOrWhiteSpace(g.Title)
                    && g.Title.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0);
            }

            var list = items.ToList();
            if (list.Count == 0)
            {
                GifStatusText.Text = Loc.T(_gifFavoritesMode ? "Picker_GifFavoritesEmpty" : "Picker_GifEmpty");
                GifStatusText.Visibility = Visibility.Visible;
                return;
            }

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            int rows = (list.Count + 1) / 2;
            for (int r = 0; r < rows; r++)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            for (int i = 0; i < list.Count; i++)
            {
                var gif = list[i];
                var tile = BuildGifTile(gif);
                Grid.SetRow(tile, i / 2);
                Grid.SetColumn(tile, i % 2);
                grid.Children.Add(tile);
            }

            GifGridHost.Children.Add(grid);
        }

        private FrameworkElement BuildGifTile(DiscordGifItem gif)
        {
            var tile = new Grid
            {
                Height = 94,
                Margin = new Thickness(2),
                Background = new SolidColorBrush(Color.FromArgb(255, 0x20, 0x20, 0x20)),
            };

            if (!string.IsNullOrWhiteSpace(gif.PreviewUrl))
            {
                tile.Children.Add(new Image
                {
                    Stretch = Stretch.UniformToFill,
                    Source = ImageDiskCache.GetOrCreateBitmap(gif.PreviewUrl, 140),
                });
            }

            if (!string.IsNullOrWhiteSpace(gif.Title))
            {
                tile.Children.Add(new Border
                {
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Background = new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0)),
                    Padding = new Thickness(5, 2, 5, 3),
                    IsHitTestVisible = false,
                    Child = new TextBlock
                    {
                        Text = gif.Title,
                        FontSize = 11,
                        Foreground = new SolidColorBrush(Colors.White),
                        MaxLines = 1,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    }
                });
            }

            bool isFav = FavoriteGifsStore.Contains(gif);
            var starIcon = new FontIcon
            {
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                Glyph = isFav ? "\uE735" : "\uE734",
                FontSize = 12,
                Foreground = new SolidColorBrush(isFav ? Color.FromArgb(255, 0xFF, 0xB9, 0x00) : Colors.White),
            };
            var starButton = new Button
            {
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0)),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Content = starIcon,
            };
            starButton.Tapped += (s, e) =>
            {
                e.Handled = true;
                var nowFav = FavoriteGifsStore.Toggle(gif);
                starIcon.Glyph = nowFav ? "\uE735" : "\uE734";
                starIcon.Foreground = new SolidColorBrush(nowFav ? Color.FromArgb(255, 0xFF, 0xB9, 0x00) : Colors.White);
                UpdateGifFilterButtons();
                if (_gifFavoritesMode)
                {
                    _currentGifs = FavoriteGifsStore.GetAll();
                    RenderGifGrid(_currentGifs);
                }
            };
            tile.Children.Add(starButton);

            tile.Tapped += (s, e) => GifPicked?.Invoke(this, gif);
            return tile;
        }

        #endregion

        #region Stickers Tab

        private void StickerSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_stickerSearchTimer == null)
            {
                _stickerSearchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
                _stickerSearchTimer.Tick += (_, __) =>
                {
                    _stickerSearchTimer.Stop();
                    RenderStickerSections();
                };
            }

            _stickerSearchTimer.Stop();
            _stickerSearchTimer.Start();
        }

        private void StickerSearchButton_Click(object sender, RoutedEventArgs e)
        {
            InputPane.GetForCurrentView()?.TryHide();
            _stickerSearchTimer?.Stop();
            RenderStickerSections();
        }

        private async Task LoadStickersAsync()
        {
            if (_stickersLoading)
                return;

            var client = Channel?.Discord as DiscordClient ?? DiscordManager.Discord;
            if (client == null)
                return;

            if (_cachedStandardPacks == null && client.CurrentUser?.HasNitro() == true)
            {
                _stickersLoading = true;
                ClearStickerSections();
                StickerStatusText.Visibility = Visibility.Collapsed;
                StickerProgress.IsActive = true;
                StickerProgress.Visibility = Visibility.Visible;

                try
                {
                    _cachedStandardPacks = await client.GetStickerPacksAsync();
                }
                catch (Exception ex)
                {
                    VoiceDiagnostics.Log("Пикер стикеров: паки", ex);
                    _cachedStandardPacks = Array.Empty<DiscordMessageStickerPack>();
                }
                finally
                {
                    _stickersLoading = false;
                    StickerProgress.IsActive = false;
                    StickerProgress.Visibility = Visibility.Collapsed;
                }
            }

            RenderStickerSections();
        }

        private void RenderStickerSections()
        {
            if (Channel == null)
                return;

            var client = Channel.Discord as DiscordClient ?? DiscordManager.Discord;
            if (client == null)
                return;

            var query = StickerSearchBox.Text?.Trim() ?? "";
            var hasQuery = !string.IsNullOrEmpty(query);
            var hasNitro = client.CurrentUser?.HasNitro() == true;

            bool canExternal;
            try
            {
                canExternal = hasNitro && (Channel.IsPrivate || Channel.CurrentPermissions.HasPermission(Permissions.UseExternalStickers));
            }
            catch
            {
                canExternal = false;
            }

            bool Matches(DiscordMessageSticker st)
            {
                if (st == null)
                    return false;
                if (st.Type == StickerType.Guild && !st.Available)
                    return false;
                if (!hasQuery)
                    return true;
                if (!string.IsNullOrEmpty(st.Name) && st.Name.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0)
                    return true;
                if (st.Tags != null && st.Tags.Any(t => !string.IsNullOrEmpty(t) && t.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0))
                    return true;
                return false;
            }

            var sections = new List<(string Title, List<DiscordMessageSticker> Items)>();
            var currentGuild = Channel.Guild;
            if (currentGuild?.Stickers != null)
            {
                var own = currentGuild.Stickers.Values.Where(Matches).OrderBy(s => s.Name).ToList();
                if (own.Count > 0)
                    sections.Add((currentGuild.Name, own));
            }

            if (canExternal)
            {
                var order = EmojiUtilities.GetOrderedGuildsList();
                var rank = new Dictionary<ulong, int>(order.Count);
                for (int i = 0; i < order.Count; i++)
                    rank[order[i]] = i;

                foreach (var g in client.Guilds.Values.OrderBy(x => rank.TryGetValue(x.Id, out var r) ? r : int.MaxValue))
                {
                    if (currentGuild != null && g.Id == currentGuild.Id)
                        continue;
                    if (g.Stickers == null || g.Stickers.Count == 0)
                        continue;

                    var list = g.Stickers.Values.Where(Matches).OrderBy(s => s.Name).ToList();
                    if (list.Count > 0)
                        sections.Add((g.Name, list));
                }
            }

            if (hasNitro && _cachedStandardPacks != null)
            {
                foreach (var pack in _cachedStandardPacks)
                {
                    if (pack?.Stickers == null || pack.Stickers.Count == 0)
                        continue;

                    var list = pack.Stickers.Values.Where(Matches).OrderBy(s => s.SortValue).ThenBy(s => s.Name).ToList();
                    if (list.Count > 0)
                        sections.Add((pack.Name, list));
                }
            }

            ClearStickerSections();
            StickerStatusText.Visibility = Visibility.Collapsed;

            if (sections.Count == 0)
            {
                StickerStatusText.Text = Loc.T("Picker_StickersEmpty");
                StickerStatusText.Visibility = Visibility.Visible;
                return;
            }

            foreach (var (title, list) in sections)
            {
                StickerSectionsHost.Children.Add(new TextBlock
                {
                    Text = (title ?? "").ToUpperInvariant(),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    CharacterSpacing = 80,
                    Opacity = 0.72,
                    Margin = new Thickness(2, 8, 2, 4),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });

                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                int rows = (list.Count + 2) / 3;
                for (int r = 0; r < rows; r++)
                    grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                for (int i = 0; i < list.Count; i++)
                {
                    var sticker = list[i];
                    var tile = BuildStickerTile(sticker);
                    Grid.SetRow(tile, i / 3);
                    Grid.SetColumn(tile, i % 3);
                    grid.Children.Add(tile);
                }

                StickerSectionsHost.Children.Add(grid);
            }

            // Wait for this result set to be arranged, even when the new search has the same row count.
            StickerSectionsHost.LayoutUpdated += OnStickersArranged;
        }

        private HashSet<Border> _shownStickers = new HashSet<Border>();

        private void ClearStickerSections()
        {
            StickerSectionsHost.LayoutUpdated -= OnStickersArranged;
            _shownStickers.Clear();
            StickerSectionsHost.Children.Clear();
        }

        private void OnStickersArranged(object sender, object args)
        {
            StickerSectionsHost.LayoutUpdated -= OnStickersArranged;
            RefreshStickerPreviews();
        }

        private void RefreshStickerPreviews()
        {
            if (_activeTab != 2 || StickerViewport.ViewportHeight <= 0)
                return;

            // StackPanel does not virtualize. Materialize only visible rows, and free old bitmaps.
            var shown = new HashSet<Border>();
            double top = StickerViewport.VerticalOffset;
            double bottom = top + StickerViewport.ViewportHeight;
            foreach (var section in StickerSectionsHost.Children)
            {
                if (section is not Grid grid || grid.RowDefinitions.Count == 0)
                    continue;
                var slot = Windows.UI.Xaml.Controls.Primitives.LayoutInformation.GetLayoutSlot(grid);
                if (slot.Y >= bottom)
                    break;
                if (slot.Height <= 0 || slot.Bottom <= top)
                    continue;
                double row = slot.Height / grid.RowDefinitions.Count;
                int first = Math.Max(0, (int)Math.Floor((top - slot.Y) / row)) * 3;
                int end = Math.Min(grid.Children.Count, (int)Math.Ceiling((bottom - slot.Y) / row) * 3);
                for (int i = first; i < end; i++)
                {
                    if (grid.Children[i] is Border tile && tile.Tag is DiscordMessageSticker sticker)
                    {
                        tile.Child ??= Messages.StickerControl.Preview(sticker.Id, sticker.Name, sticker.FormatType, true);
                        shown.Add(tile);
                    }
                }
            }

            foreach (var old in _shownStickers)
                if (!shown.Contains(old))
                    old.Child = null;
            _shownStickers = shown;
        }

        private FrameworkElement BuildStickerTile(DiscordMessageSticker sticker)
        {
            var tile = new Border
            {
                Height = 88,
                Margin = new Thickness(2),
                Background = new SolidColorBrush(Color.FromArgb(255, 0x20, 0x20, 0x20)),
                Tag = sticker,
            };
            ToolTipService.SetToolTip(tile, sticker.Name ?? "");
            tile.Tapped += (s, e) => StickerPicked?.Invoke(this, sticker);
            return tile;
        }

        #endregion
    }
}
