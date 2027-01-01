using System;
using System.Collections.Generic;
using System.Linq;
using System.Web;
using System.Windows.Input;
using DSharpPlus.Entities;
using Unicord.Universal.Commands.Generic;
using Unicord.Universal.Utilities;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.UI.Xaml.Media.Imaging;

namespace Unicord.Universal.Models.Messages
{
    public enum AttachmentType
    {
        Image,
        Audio,
        Video,
        Svg,
        Generic
    }

    public class AttachmentViewModel : ViewModelBase
    {
        // a set of known media file extensions for use as a heuristic
        private static readonly HashSet<string> _mediaExtensions =
              [".gifv", ".mp4", ".mov", ".webm", ".wmv", ".avi", ".mkv", ".ogv", ".mp3", ".m4a", ".aac", ".wav", ".wma", ".flac", ".ogg", ".oga", ".opus", ".mpg", ".mpeg"];

        private static readonly HashSet<string> _imageExtensions =
            [".png", ".apng", ".jpg", ".jpeg", ".gif", ".webp", ".bmp"];

        private readonly DiscordAttachment _attachment;
        private readonly Uri _original;
        private AttachmentType _type;
        private Size? _naturalSize;
        private object _source;
        private bool _sourceInvalidated;
        private string _posterSource = "";

        private MediaSource _mediaSource;
        private MediaPlaybackItem _mediaPlaybackItem;

        public AttachmentViewModel(DiscordAttachment attachment, ViewModelBase parent)
            : base(parent)
        {
            _attachment = attachment;
            _original = WebUri(attachment.Url);
            var proxy = WebUri(attachment.ProxyUrl);
            ProxyUrl = (proxy ?? _original)?.OriginalString;
            _type = GetAttachmentType(attachment, _original);
            if (_original == null && (_type != AttachmentType.Image || proxy == null))
                _type = AttachmentType.Generic;
            _sourceInvalidated = false;
            if (attachment.DurationSeconds != null && attachment.Waveform != null)
            {
                var isOutgoing = parent is MessageViewModel mvm && mvm.Author?.IsCurrent == true && mvm.Parent?.Channel != null;
                Voice = new VoiceMessageViewModel(attachment, this, isOutgoing);
            }

            DownloadProgress = new ProgressInfo();
            DownloadCommand = new DownloadCommand(attachment.Url, DownloadProgress);

            ShareProgress = new ProgressInfo();
            ShareCommand = new ShareCommand(attachment.Url, attachment.FileName, ShareProgress);

            if (_type == AttachmentType.Video && proxy != null && attachment.Width > 0)
            {
                var thumbUrl = new UriBuilder(proxy);
                var query = HttpUtility.ParseQueryString(thumbUrl.Query);
                query["format"] = WebPHelpers.ShouldUseWebP ? "webp" : "jpeg";
                thumbUrl.Query = query.ToString();

                _posterSource = thumbUrl.Uri.ToString();
            }
        }

        /// <summary>A voice message (player with waveform) instead of a plain audio file.</summary>
        public VoiceMessageViewModel Voice { get; }
        public bool IsVoiceMessage => Voice != null;

        public string FileName =>
            _attachment.FileName;
        public string FileSize =>
            Tools.ToFileSizeString(_attachment.FileSize);
        public string Url =>
            _attachment.Url;
        public string ProxyUrl { get; }
        public bool IsSpoiler =>
            _attachment.FileName?.StartsWith("SPOILER_", StringComparison.Ordinal) == true;
        public double NaturalWidth =>
            _attachment.Width is not (null or 0) ? _attachment.Width.Value : _naturalSize?.Width ?? double.NaN;
        public double NaturalHeight =>
            _attachment.Height is not (null or 0) ? _attachment.Height.Value : _naturalSize?.Height ?? double.NaN;
        public AttachmentType Type { get => _type; private set => OnPropertySet(ref _type, value); }

        public object Source =>
            GetOrCreateSource();
        public string PosterSource { get => _posterSource; private set => OnPropertySet(ref _posterSource, value); }

        public bool IsVideo =>
            Type == AttachmentType.Video;
        public bool IsAudio =>
            Type == AttachmentType.Audio;

        public ICommand DownloadCommand { get; }
        public ICommand ShareCommand { get; }
        public ICommand CopyCommand { get; set; }

        public ProgressInfo DownloadProgress { get; set; }
        public ProgressInfo ShareProgress { get; set; }

        private object GetOrCreateSource()
        {
            if (_source != null && !_sourceInvalidated) return _source;

            _source = null;
            _sourceInvalidated = false;

            if (_mediaSource != null)
            {
                _mediaSource.Dispose();
                _mediaSource = null;
                _mediaPlaybackItem = null;
            }

            switch (_type)
            {
                case AttachmentType.Image:
                    _source = ProxyUrl;
                    break;
                case AttachmentType.Svg:
                    _source = new SvgImageSource(_original) { RasterizePixelWidth = 480 };
                    break;
                case AttachmentType.Audio:
                case AttachmentType.Video:
                    var mediaUri = _original;
                    _mediaSource = MediaSource.CreateFromUri(mediaUri);
                    _mediaSource.OpenOperationCompleted += (s, a) =>
                    {
                        if (a.Error != null)
                            Services.VoiceDiagnostics.MediaFailure(_type == AttachmentType.Video ? "видео-вложение" : "аудио-вложение",
                                mediaUri, $"0x{a.Error.ExtendedError?.HResult:X8}");
                    };
                    _mediaPlaybackItem = new MediaPlaybackItem(_mediaSource);
                    _mediaPlaybackItem.VideoTracksChanged += OnVideoTracksLoaded;
                    _mediaPlaybackItem.AudioTracksChanged += OnAudioTracksLoaded;
                    _source = _mediaPlaybackItem;
                    break;
                case AttachmentType.Generic:
                default:
                    return null;
            }

            return _source;
        }

        // these callbacks aren't on the UI thread doofus.
        private void OnVideoTracksLoaded(MediaPlaybackItem sender, IVectorChangedEventArgs args)
        {
            var track = sender.VideoTracks.OrderByDescending(d => { var props = d.GetEncodingProperties(); return props.Width * props.Height; })
                                            .FirstOrDefault();

            if (track != null)
            {
                var props = track.GetEncodingProperties();

                syncContext.Post((_) =>
                {
                    _naturalSize = new Size(props.Width, props.Height);
                    _type = AttachmentType.Video;
                    InvokePropertyChanged(nameof(NaturalWidth));
                    InvokePropertyChanged(nameof(NaturalHeight));
                    InvokePropertyChanged(nameof(Type));
                    InvokePropertyChanged(nameof(IsVideo));
                    InvokePropertyChanged(nameof(IsAudio));
                }, null);
            }
            else
            {
                syncContext.Post((_) =>
                {
                    _type = AttachmentType.Audio;
                    InvokePropertyChanged(nameof(Type));
                    InvokePropertyChanged(nameof(IsVideo));
                    InvokePropertyChanged(nameof(IsAudio));
                }, null);
            }
        }

        private void OnAudioTracksLoaded(MediaPlaybackItem sender, IVectorChangedEventArgs args)
        {

        }

        private static Uri WebUri(string value)
            => Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == "https" || uri.Scheme == "http") ? uri : null;

        // Metadata may not be a valid Windows file path.
        private static string Extension(string value)
        {
            var dot = value?.LastIndexOf('.') ?? -1;
            return dot < 0 ? "" : value.Substring(dot).ToLowerInvariant();
        }

        public static AttachmentType GetAttachmentType(DiscordAttachment attachment)
            => GetAttachmentType(attachment, WebUri(attachment.Url));

        private static AttachmentType GetAttachmentType(DiscordAttachment attachment, Uri original)
        {
            // MediaSource opens the original. A raster path must not be sent to the player,
            // even when a stale MIME type or filename says video. Never inspect a poster or query here.
            var originalExtension = Extension(original?.AbsolutePath);
            if (_imageExtensions.Contains(originalExtension))
                return AttachmentType.Image;

            var mimeType = attachment.MediaType?.Trim();
            if (mimeType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true) return AttachmentType.Video;
            if (mimeType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true) return AttachmentType.Audio;
            if (mimeType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true) return AttachmentType.Image;

            // Older attachments may lack a MIME type or a filename.
            var fileExtension = _mediaExtensions.Contains(originalExtension) ? originalExtension : Extension(attachment.FileName);
            if (fileExtension == ".svg") return AttachmentType.Svg;
            if (_imageExtensions.Contains(fileExtension)) return AttachmentType.Image;

            if (_mediaExtensions.Contains(fileExtension))
            {
                // discord doesn't return proper width/height information for some video formats
                // as such, once the media is loaded this may change.
                if (attachment.Width is (0 or null) && attachment.Height is (0 or null))
                    return AttachmentType.Audio;

                return AttachmentType.Video;
            }

            if (attachment.Width is not (0 or null) && attachment.Height is not (0 or null))
                return AttachmentType.Image;

            return AttachmentType.Generic;
        }
    }
}
