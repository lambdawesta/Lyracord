using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DSharpPlus;
using DSharpPlus.Entities;
using Unicord.Universal.Services;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;

namespace Unicord.Universal.Dialogs
{
    /// <summary>
    /// New post in a forum: title, first message, tags (at most 5; required when the forum says so; moderated tags only
    /// with Manage Threads) and one optional picture. Built in code so it follows the Metro theme of the page.
    /// </summary>
    internal sealed class CreateForumPostDialog : ContentDialog
    {
        private const int MaxTags = 5;

        private readonly DiscordForumChannel _forum;
        private readonly TextBox _title;
        private readonly TextBox _message;
        private readonly List<(ToggleButton Button, DiscordForumTag Tag)> _tags = new();
        private readonly TextBlock _attachmentText;
        private readonly TextBlock _error;
        private const int MaxFiles = 10;
        private readonly List<StorageFile> _attachments = new();

        /// <summary>The created post (thread and first message) once Publish succeeded.</summary>
        public DiscordForumPostStarter Result { get; private set; }

        public CreateForumPostDialog(DiscordForumChannel forum)
        {
            _forum = forum;
            Title = Loc.T("Forum_NewPost");
            PrimaryButtonText = Loc.T("Forum_Publish");
            CloseButtonText = Loc.T("Common_Cancel");
            DefaultButton = ContentDialogButton.Primary;
            Utilities.UIUtilities.KeepClearOfSystemBars(this);

            var panel = new StackPanel();

            if (!string.IsNullOrWhiteSpace(forum.Topic))
            {
                // forum guidelines, like the official client shows above the composer
                panel.Children.Add(new TextBlock
                {
                    Text = forum.Topic,
                    TextWrapping = TextWrapping.Wrap,
                    MaxLines = 4,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Opacity = 0.7,
                    FontSize = 13,
                    Margin = new Thickness(0, 0, 0, 10),
                });
            }

            _title = new TextBox
            {
                PlaceholderText = Loc.T("Forum_PostTitle"),
                MaxLength = 100,
                Margin = new Thickness(0, 0, 0, 8),
            };
            panel.Children.Add(_title);

            _message = new TextBox
            {
                PlaceholderText = Loc.T("Forum_PostMessage"),
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 100,
                MaxHeight = 220,
                MaxLength = 2000,
                Margin = new Thickness(0, 0, 0, 8),
            };
            ScrollViewer.SetVerticalScrollBarVisibility(_message, ScrollBarVisibility.Auto);
            panel.Children.Add(_message);

            var canModerate = forum.CurrentPermissions.HasPermission(Permissions.ManageThreads);
            var tags = (forum.AvailableTags ?? Array.Empty<DiscordForumTag>())
                .Where(t => t != null && (!t.Moderated || canModerate))
                .ToList();
            if (tags.Count > 0)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = forum.RequiresTag ? Loc.T("Forum_TagsRequired") : Loc.T("Forum_Tags"),
                    FontSize = 13,
                    Opacity = 0.7,
                    Margin = new Thickness(0, 4, 0, 4),
                });
                // a plain wrapping panel: tags flow onto as many lines as needed
                var wrapPanel = new Microsoft.Toolkit.Uwp.UI.Controls.WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
                foreach (var tag in tags)
                {
                    var label = string.IsNullOrEmpty(tag.EmojiName) ? tag.Name : tag.EmojiName + " " + tag.Name;
                    var button = new ToggleButton
                    {
                        Content = label,
                        Margin = new Thickness(0, 0, 6, 6),
                        Padding = new Thickness(10, 4, 10, 4),
                        FontSize = 13,
                    };
                    button.Checked += (s, e) =>
                    {
                        if (_tags.Count(t => t.Button.IsChecked == true) > MaxTags)
                        {
                            ((ToggleButton)s).IsChecked = false;
                            ShowError(Loc.T("Forum_MaxTags"));
                        }
                    };
                    _tags.Add((button, tag));
                    wrapPanel.Children.Add(button);
                }
                panel.Children.Add(wrapPanel);
            }

            var attachRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            var attach = new Button { Content = Loc.T("Forum_AttachImage"), Padding = new Thickness(10, 4, 10, 4) };
            attach.Click += async (s, e) => await PickAttachmentAsync();
            _attachmentText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Opacity = 0.7, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 200 };
            attachRow.Children.Add(attach);
            attachRow.Children.Add(_attachmentText);
            panel.Children.Add(attachRow);

            _error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xED, 0x42, 0x45)), Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };
            panel.Children.Add(_error);

            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            PrimaryButtonClick += OnPublish;
        }

        private async System.Threading.Tasks.Task PickAttachmentAsync()
        {
            try
            {
                var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary, ViewMode = PickerViewMode.Thumbnail };
                foreach (var ext in new[] { ".jpg", ".jpeg", ".png", ".gif", ".webp", ".mp4" })
                    picker.FileTypeFilter.Add(ext);
                var files = await picker.PickMultipleFilesAsync();
                if (files == null || files.Count == 0)
                    return;
                foreach (var file in files)
                {
                    if (_attachments.Count >= MaxFiles)
                    {
                        ShowError(Loc.T("Forum_MaxFiles"));
                        break;
                    }
                    if (!_attachments.Any(a => a.Path == file.Path))
                        _attachments.Add(file);
                }
                _attachmentText.Text = string.Join(", ", _attachments.Select(a => a.Name));
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
            }
        }

        private void ShowError(string text)
        {
            _error.Text = text ?? string.Empty;
            _error.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private async void OnPublish(ContentDialog sender, ContentDialogButtonClickEventArgs args)
        {
            var deferral = args.GetDeferral();
            args.Cancel = true; // stays open until the post is created
            try
            {
                var title = (_title.Text ?? string.Empty).Trim();
                var text = (_message.Text ?? string.Empty).Trim();
                var selected = _tags.Where(t => t.Button.IsChecked == true).Select(t => t.Tag).ToList();

                if (title.Length == 0) { ShowError(Loc.T("Forum_NeedTitle")); return; }
                if (text.Length == 0 && _attachments.Count == 0) { ShowError(Loc.T("Forum_NeedContent")); return; }
                if (_forum.RequiresTag && selected.Count == 0 && _tags.Count > 0) { ShowError(Loc.T("Forum_NeedTag")); return; }

                ShowError(null);
                IsPrimaryButtonEnabled = false;

                var message = new DiscordMessageBuilder();
                if (text.Length > 0)
                    message.WithContent(text);

                var streams = new List<Stream>();
                try
                {
                    foreach (var file in _attachments)
                    {
                        var stream = await file.OpenStreamForReadAsync();
                        streams.Add(stream);
                        message.AddFile(file.Name, stream);
                    }

                    var builder = new ForumPostBuilder().WithName(title).WithMessage(message);
                    foreach (var tag in selected)
                        builder.AddTag(tag);

                    Result = await _forum.CreateForumPostAsync(builder);
                }
                finally
                {
                    foreach (var stream in streams)
                        stream.Dispose();
                }

                VoiceDiagnostics.Log($"Форум: создан пост (тегов {selected.Count}, файлов {_attachments.Count})");
                args.Cancel = false;
                Hide();
            }
            catch (Exception ex)
            {
                IsPrimaryButtonEnabled = true;
                ShowError(Loc.F("Forum_PostFailed", ex.Message));
                try { VoiceDiagnostics.Log("Форум: пост не создан", ex); } catch (Exception) { }
            }
            finally
            {
                deferral.Complete();
            }
        }
    }
}
