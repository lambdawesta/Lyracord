using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.Exceptions;
using Unicord.Universal.Services;
using Unicord.Universal.Utilities;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Unicord.Universal.Dialogs
{
    /// <summary>
    /// Metro dialog for creating and posting a Discord poll in a channel.
    /// </summary>
    internal sealed class CreatePollDialog : ContentDialog
    {
        private const int MaxQuestionLength = 300;
        private const int MaxAnswerLength = 55;
        private const int MinAnswers = 2;
        private const int MaxAnswers = 10;
        private const int DefaultDurationIndex = 3; // 24 hours

        private static readonly int[] DurationHours = { 1, 4, 8, 24, 72, 168, 336 };
        private static bool _isOpen;

        private sealed class AnswerRow
        {
            public Grid Container;
            public TextBox Box;
            public Button RemoveButton;
        }

        private readonly DiscordChannel _channel;
        private readonly TextBox _questionBox;
        private readonly StackPanel _answersPanel;
        private readonly List<AnswerRow> _answerRows = new List<AnswerRow>();
        private readonly Button _addAnswerButton;
        private readonly ComboBox _durationBox;
        private readonly CheckBox _allowMultipleBox;
        private readonly TextBlock _statusText;
        private readonly TextBlock _errorText;
        private readonly Button _sendButton;
        private readonly Button _cancelButton;

        private bool _busy;
        private bool _sent;

        private CreatePollDialog(DiscordChannel channel)
        {
            _channel = channel;

            UIUtilities.ApplyMetroDialogStyle(this, Loc.T("Poll_CreateTitle"));

            var panel = new StackPanel();

            _questionBox = new TextBox
            {
                Header = Loc.T("Poll_QuestionHeader"),
                PlaceholderText = Loc.T("Poll_QuestionPlaceholder"),
                MaxLength = MaxQuestionLength,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12),
            };
            panel.Children.Add(_questionBox);

            panel.Children.Add(new TextBlock
            {
                Text = Loc.T("Poll_AnswersHeader"),
                Margin = new Thickness(0, 0, 0, 6),
            });

            _answersPanel = new StackPanel();
            panel.Children.Add(_answersPanel);

            _addAnswerButton = UIUtilities.CreateMetroDialogButton(Loc.T("Poll_AddAnswer"), accent: false);
            _addAnswerButton.Margin = new Thickness(0, 2, 0, 12);
            _addAnswerButton.Click += (s, e) => AddAnswerRow(focusNew: true);
            panel.Children.Add(_addAnswerButton);

            for (int i = 0; i < MinAnswers; i++)
                AddAnswerRow(focusNew: false);

            _durationBox = new ComboBox
            {
                Header = Loc.T("Poll_DurationHeader"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = new[]
                {
                    Loc.T("Poll_Duration1h"),
                    Loc.T("Poll_Duration4h"),
                    Loc.T("Poll_Duration8h"),
                    Loc.T("Poll_Duration24h"),
                    Loc.T("Poll_Duration3d"),
                    Loc.T("Poll_Duration1w"),
                    Loc.T("Poll_Duration2w"),
                },
                SelectedIndex = DefaultDurationIndex,
                Margin = new Thickness(0, 0, 0, 10),
            };
            panel.Children.Add(_durationBox);

            _allowMultipleBox = new CheckBox
            {
                Content = Loc.T("Poll_AllowMultiple"),
                Margin = new Thickness(0, 0, 0, 6),
            };
            panel.Children.Add(_allowMultipleBox);

            _statusText = new TextBlock
            {
                FontSize = 13,
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
                Visibility = Visibility.Collapsed,
            };
            panel.Children.Add(_statusText);

            _errorText = new TextBlock
            {
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23)),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
                Visibility = Visibility.Collapsed,
            };
            panel.Children.Add(_errorText);

            var buttons = new Grid { Margin = new Thickness(0, 14, 0, 4) };
            _sendButton = UIUtilities.CreateMetroDialogButton(Loc.T("Poll_Send"), accent: true);
            _sendButton.Margin = new Thickness(0, 0, 6, 0);
            _sendButton.Click += async (s, e) => await RunSendAsync();
            AddButton(buttons, _sendButton);

            _cancelButton = UIUtilities.CreateMetroDialogButton(Loc.T("Poll_Cancel"), accent: false);
            _cancelButton.Margin = new Thickness(6, 0, 0, 0);
            _cancelButton.Click += (s, e) =>
            {
                if (!_busy)
                    Hide();
            };
            AddButton(buttons, _cancelButton);
            panel.Children.Add(buttons);

            Content = new ScrollViewer
            {
                Content = panel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };

            Opened += (s, e) => _questionBox.Focus(FocusState.Programmatic);
            Closing += (s, e) =>
            {
                if (_busy && !_sent)
                    e.Cancel = true;
            };
        }

        private static void AddButton(Grid grid, Button button)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(button, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(button);
        }

        private void AddAnswerRow(bool focusNew)
        {
            if (_busy || _answerRows.Count >= MaxAnswers)
                return;

            var index = _answerRows.Count;
            var rowGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var box = new TextBox
            {
                PlaceholderText = Loc.F("Poll_AnswerPlaceholder", index + 1),
                MaxLength = MaxAnswerLength,
            };
            rowGrid.Children.Add(box);

            Button removeButton = null;
            if (index >= MinAnswers)
            {
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                removeButton = new Button
                {
                    Content = new FontIcon
                    {
                        FontFamily = new FontFamily("Segoe MDL2 Assets"),
                        Glyph = "\uE711",
                        FontSize = 14,
                    },
                    Width = 36,
                    Height = 36,
                    MinWidth = 0,
                    MinHeight = 0,
                    Margin = new Thickness(6, 0, 0, 0),
                    Padding = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = new SolidColorBrush(Colors.Transparent),
                    BorderThickness = new Thickness(0),
                };
                Grid.SetColumn(removeButton, 1);
                rowGrid.Children.Add(removeButton);
            }

            var row = new AnswerRow
            {
                Container = rowGrid,
                Box = box,
                RemoveButton = removeButton,
            };

            if (removeButton != null)
                removeButton.Click += (s, e) => RemoveAnswerRow(row);

            _answerRows.Add(row);
            _answersPanel.Children.Add(rowGrid);
            UpdateAddAnswerVisibility();

            if (focusNew)
                box.Focus(FocusState.Programmatic);
        }

        private void RemoveAnswerRow(AnswerRow row)
        {
            if (_busy || _answerRows.Count <= MinAnswers)
                return;

            var idx = _answerRows.IndexOf(row);
            if (idx < MinAnswers)
                return;

            _answerRows.RemoveAt(idx);
            _answersPanel.Children.Remove(row.Container);

            for (int i = 0; i < _answerRows.Count; i++)
                _answerRows[i].Box.PlaceholderText = Loc.F("Poll_AnswerPlaceholder", i + 1);

            UpdateAddAnswerVisibility();
        }

        private void UpdateAddAnswerVisibility()
        {
            _addAnswerButton.Visibility = _answerRows.Count < MaxAnswers
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void ShowError(string message)
        {
            _errorText.Text = message ?? "";
            _errorText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void SetControlsEnabled(bool enabled)
        {
            _questionBox.IsEnabled = enabled;
            foreach (var row in _answerRows)
            {
                row.Box.IsEnabled = enabled;
                if (row.RemoveButton != null)
                    row.RemoveButton.IsEnabled = enabled;
            }
            _addAnswerButton.IsEnabled = enabled;
            _durationBox.IsEnabled = enabled;
            _allowMultipleBox.IsEnabled = enabled;
            _sendButton.IsEnabled = enabled;
            _cancelButton.IsEnabled = enabled;
        }

        private async Task RunSendAsync()
        {
            if (_busy)
                return;

            ShowError(null);
            _statusText.Visibility = Visibility.Collapsed;

            var question = (_questionBox.Text ?? "").Trim();
            if (question.Length == 0)
            {
                ShowError(Loc.T("Poll_QuestionRequired"));
                _questionBox.Focus(FocusState.Programmatic);
                return;
            }

            var answers = new List<string>();
            TextBox firstEmptyBox = null;
            foreach (var row in _answerRows)
            {
                var text = (row.Box.Text ?? "").Trim();
                if (text.Length > 0)
                    answers.Add(text);
                else if (firstEmptyBox == null)
                    firstEmptyBox = row.Box;
            }

            if (answers.Count < MinAnswers)
            {
                ShowError(Loc.T("Poll_MinAnswersRequired"));
                (firstEmptyBox ?? _answerRows[0].Box).Focus(FocusState.Programmatic);
                return;
            }

            var durIdx = _durationBox.SelectedIndex;
            if (durIdx < 0 || durIdx >= DurationHours.Length)
                durIdx = DefaultDurationIndex;
            var hours = DurationHours[durIdx];
            var multi = _allowMultipleBox.IsChecked == true;

            _busy = true;
            SetControlsEnabled(false);
            _statusText.Text = Loc.T("Poll_Sending");
            _statusText.Visibility = Visibility.Visible;

            try
            {
                var client = _channel.Discord as DiscordClient ?? DiscordManager.Discord;
                if (client == null)
                {
                    ShowError(Loc.T("Poll_Failed"));
                    return;
                }

                await client.SendPollAsync(_channel.Id, question, answers, hours, multi);
                _sent = true;
                Hide();
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Создание опроса", ex);
                var message = Loc.T("Poll_Failed");
                if (ex is DiscordException dex && !string.IsNullOrWhiteSpace(dex.JsonMessage))
                    message = $"{message} ({dex.JsonMessage})";
                ShowError(message);
            }
            finally
            {
                _busy = false;
                _statusText.Visibility = Visibility.Collapsed;
                if (!_sent)
                    SetControlsEnabled(true);
            }
        }

        internal static async Task<bool> ShowAsync(DiscordChannel channel)
        {
            if (_isOpen || channel == null)
                return false;

            _isOpen = true;
            try
            {
                var dlg = new CreatePollDialog(channel);
                await ((ContentDialog)dlg).ShowAsync();
                return dlg._sent;
            }
            catch (Exception ex)
            {
                VoiceDiagnostics.Log("Создание опроса", ex);
                return false;
            }
            finally
            {
                _isOpen = false;
            }
        }
    }
}
