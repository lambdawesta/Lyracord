using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Dialogs
{
    /// <summary>
    /// Metro dialog showing per-category disk cache sizes (avatars/emoji, chat media, guild cache, temp/logs)
    /// with per-category and full-cleanup actions.
    /// </summary>
    internal sealed class CacheManagerDialog : ContentDialog
    {
        private static bool _isOpen;

        private readonly TextBlock _totalText;
        private readonly TextBlock _imagesMeta;
        private readonly TextBlock _chatMediaMeta;
        private readonly TextBlock _guildsMeta;
        private readonly TextBlock _tempMeta;
        private readonly List<Button> _actionButtons = new List<Button>();
        private readonly Button _clearAllButton;
        private readonly Button _closeButton;
        private bool _changed;

        private CacheManagerDialog()
        {
            UIUtilities.ApplyMetroDialogStyle(this, Loc.T("Cache_DialogTitle"));

            var panel = new StackPanel();

            _totalText = new TextBlock
            {
                Text = Loc.T("Settings_CacheLoading"),
                FontSize = 14,
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12),
            };
            panel.Children.Add(_totalText);

            _imagesMeta = AddCategoryRow(panel, Loc.T("Cache_CatImages"), () => CacheManagerService.ClearImagesAsync());
            _chatMediaMeta = AddCategoryRow(panel, Loc.T("Cache_CatChatMedia"), () => CacheManagerService.ClearChatMediaAsync());
            _guildsMeta = AddCategoryRow(panel, Loc.T("Cache_CatGuilds"), () => CacheManagerService.ClearGuildCacheAsync());
            _tempMeta = AddCategoryRow(panel, Loc.T("Cache_CatTemp"), () => CacheManagerService.ClearTempFilesAsync());

            var buttons = new Grid { Margin = new Thickness(0, 14, 0, 4) };
            _clearAllButton = MakeButton(Loc.T("Cache_ClearAll"), accent: true);
            _clearAllButton.Margin = new Thickness(0, 0, 6, 0);
            _clearAllButton.Click += async (s, e) => await RunClearAsync(() => CacheManagerService.ClearAllAsync());
            AddButton(buttons, _clearAllButton);

            _closeButton = MakeButton(Loc.T("Common_Close"), accent: false);
            _closeButton.Margin = new Thickness(6, 0, 0, 0);
            _closeButton.Click += (s, e) => Hide();
            AddButton(buttons, _closeButton);
            panel.Children.Add(buttons);

            Content = new ScrollViewer
            {
                Content = panel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };

            _ = RefreshStatsAsync();
        }

        private TextBlock AddCategoryRow(Panel parent, string label, Func<Task> clearAction)
        {
            var border = new Border
            {
                BorderBrush = (Brush)Application.Current.Resources["SystemControlForegroundBaseLowBrush"],
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 8, 0, 8),
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            textStack.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var meta = new TextBlock
            {
                Text = Loc.T("Settings_CacheLoading"),
                FontSize = 12,
                Opacity = 0.65,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            textStack.Children.Add(meta);
            Grid.SetColumn(textStack, 0);
            grid.Children.Add(textStack);

            var clearBtn = UIUtilities.CreateMetroDialogButton(Loc.T("Cache_ClearOne"), accent: false);
            clearBtn.HorizontalAlignment = HorizontalAlignment.Right;
            clearBtn.MinHeight = 34;
            clearBtn.Padding = new Thickness(12, 4, 12, 4);
            clearBtn.VerticalAlignment = VerticalAlignment.Center;
            clearBtn.Click += async (s, e) => await RunClearAsync(clearAction);
            _actionButtons.Add(clearBtn);
            Grid.SetColumn(clearBtn, 1);
            grid.Children.Add(clearBtn);

            border.Child = grid;
            parent.Children.Add(border);
            return meta;
        }

        private static Button MakeButton(string text, bool accent)
            => UIUtilities.CreateMetroDialogButton(text, accent);

        private static void AddButton(Grid grid, Button button)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(button, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(button);
        }

        private void SetBusy(bool busy)
        {
            foreach (var btn in _actionButtons)
                btn.IsEnabled = !busy;
            _clearAllButton.IsEnabled = !busy;
            _closeButton.IsEnabled = !busy;
            if (busy)
                _totalText.Text = Loc.T("Cache_Clearing");
        }

        private async Task RunClearAsync(Func<Task> clearAction)
        {
            SetBusy(true);
            try
            {
                await clearAction();
                _changed = true;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Менеджер кэша: очистка", ex);
            }
            finally
            {
                await RefreshStatsAsync();
                SetBusy(false);
            }
        }

        private async Task RefreshStatsAsync()
        {
            try
            {
                var s = await CacheManagerService.GetSummaryAsync();
                _totalText.Text = Loc.F("Cache_TotalSummary", CacheManagerService.FormatSize(s.TotalBytes), s.TotalFiles);
                _imagesMeta.Text = FormatMeta(s.Images);
                _chatMediaMeta.Text = FormatMeta(s.ChatMedia);
                _guildsMeta.Text = FormatMeta(s.Guilds);
                _tempMeta.Text = FormatMeta(s.Temp);
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Менеджер кэша: подсчёт", ex);
            }
        }

        private static string FormatMeta(CacheBucketStats stats)
            => Loc.F("Cache_RowMeta", stats.Files.ToString(CultureInfo.CurrentCulture), CacheManagerService.FormatSize(stats.Bytes));

        public static async Task<bool> ShowAsync()
        {
            if (_isOpen)
                return false;

            _isOpen = true;
            bool changed = false;
            try
            {
                var dlg = new CacheManagerDialog();
                await ((ContentDialog)dlg).ShowAsync();
                changed = dlg._changed;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Менеджер кэша: диалог", ex);
            }
            finally
            {
                _isOpen = false;
            }
            return changed;
        }
    }
}
