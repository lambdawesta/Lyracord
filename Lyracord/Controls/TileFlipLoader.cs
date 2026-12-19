using System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;

namespace Unicord.Universal.Controls
{
    /// <summary>
    /// Loading screen logo: four Metro tiles that start blank (dark red) and open the Lyracord logo one after another
    /// clockwise (top left, top right, bottom right, bottom left), each turning towards the next one, like live tiles
    /// flipping to their content. The whole logo stays for a moment, the tiles close again in the same order, and the
    /// round repeats. The system splash screen is the first frame (four blank tiles and the name), so the hand-over is
    /// seamless. Only PlaneProjection rotations and the faces' opacity are animated: both run on the compositor, so the
    /// flips stay smooth while the UI thread is busy with READY.
    /// </summary>
    public sealed class TileFlipLoader : UserControl
    {
        private static readonly TimeSpan Half = TimeSpan.FromMilliseconds(220);    // edge-on after this
        private static readonly TimeSpan Stagger = TimeSpan.FromMilliseconds(260); // next tile starts
        private static readonly TimeSpan Hold = TimeSpan.FromMilliseconds(1100);   // whole logo shown
        private static readonly TimeSpan Rest = TimeSpan.FromMilliseconds(450);    // blank tiles before the next round
        private static readonly Windows.UI.Color BlankColor = Windows.UI.Color.FromArgb(255, 0x33, 0x07, 0x0A);

        private readonly Storyboard _storyboard = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        private readonly Grid _square = new Grid();
        private bool _running;

        public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
            nameof(IsActive), typeof(bool), typeof(TileFlipLoader), new PropertyMetadata(false, (d, e) => ((TileFlipLoader)d).UpdateState()));

        public static readonly DependencyProperty TileSizeProperty = DependencyProperty.Register(
            nameof(TileSize), typeof(double), typeof(TileFlipLoader), new PropertyMetadata(64.0, (d, e) => ((TileFlipLoader)d).Build()));

        public static readonly DependencyProperty GapProperty = DependencyProperty.Register(
            nameof(Gap), typeof(double), typeof(TileFlipLoader), new PropertyMetadata(4.0, (d, e) => ((TileFlipLoader)d).Build()));

        public TileFlipLoader()
        {
            IsHitTestVisible = false;
            HorizontalAlignment = HorizontalAlignment.Center;
            VerticalAlignment = VerticalAlignment.Center;
            Content = _square;
            Build();
            Loaded += (s, e) => UpdateState();
            Unloaded += (s, e) => StopAnimation();
        }

        public bool IsActive
        {
            get => (bool)GetValue(IsActiveProperty);
            set => SetValue(IsActiveProperty, value);
        }

        public double TileSize
        {
            get => (double)GetValue(TileSizeProperty);
            set => SetValue(TileSizeProperty, value);
        }

        public double Gap
        {
            get => (double)GetValue(GapProperty);
            set => SetValue(GapProperty, value);
        }

        private void Build()
        {
            var wasRunning = _running;
            StopAnimation();
            _storyboard.Children.Clear();
            _square.Children.Clear();
            _square.RowDefinitions.Clear();
            _square.ColumnDefinitions.Clear();

            var size = TileSize;
            var gap = Gap;
            var whole = size * 2 + gap;
            _square.Width = whole;
            _square.Height = whole;
            _square.RowDefinitions.Add(new RowDefinition { Height = new GridLength(size) });
            _square.RowDefinitions.Add(new RowDefinition { Height = new GridLength(gap) });
            _square.RowDefinitions.Add(new RowDefinition { Height = new GridLength(size) });
            _square.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(size) });
            _square.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(gap) });
            _square.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(size) });

            var logo = new BitmapImage(new Uri("ms-appx:///Assets/LyracordLogo.png"))
            {
                DecodePixelWidth = (int)Math.Ceiling(whole),
                DecodePixelType = DecodePixelType.Logical,
            };

            // clockwise order; each tile turns towards the next one: right, down, left, up
            var tiles = new (int Row, int Col, bool AroundY, double Direction)[]
            {
                (0, 0, true, 1),   // top left: turns right
                (0, 1, false, -1), // top right: turns down
                (1, 1, true, -1),  // bottom right: turns left
                (1, 0, false, 1),  // bottom left: turns up
            };
            var oneFlip = Half + Half;
            var round = TimeSpan.FromTicks(Stagger.Ticks * (tiles.Length - 1) + oneFlip.Ticks); // all tiles turned
            var closeStart = round + Hold;
            var cycle = closeStart + round + Rest;

            for (var i = 0; i < tiles.Length; i++)
            {
                var (row, col, aroundY, direction) = tiles[i];

                // front: this tile's quarter of the whole logo (the picture is the size of the square, shifted)
                var front = new Image
                {
                    Source = logo,
                    Stretch = Stretch.Fill,
                    Width = whole,
                    Height = whole,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(-col * (size + gap), -row * (size + gap), 0, 0),
                    Opacity = 0,
                };
                var tile = new Grid
                {
                    Width = size,
                    Height = size,
                    Background = new SolidColorBrush(BlankColor), // back: blank tile
                    Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, size, size) },
                    Projection = new PlaneProjection(),
                };
                tile.Children.Add(front);
                Grid.SetRow(tile, row * 2);
                Grid.SetColumn(tile, col * 2);
                _square.Children.Add(tile);

                var open = TimeSpan.FromTicks(Stagger.Ticks * i);
                var close = closeStart + TimeSpan.FromTicks(Stagger.Ticks * i);

                // turn: 0 -> 90 (edge-on), the face changes, -90 -> 0; once to open, once to close
                var flip = new DoubleAnimationUsingKeyFrames();
                flip.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = 0 });
                AddTurn(flip, open, direction);
                AddTurn(flip, close, direction);
                flip.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = cycle, Value = 0 });
                Storyboard.SetTarget(flip, tile);
                Storyboard.SetTargetProperty(flip, aroundY
                    ? "(UIElement.Projection).(PlaneProjection.RotationY)"
                    : "(UIElement.Projection).(PlaneProjection.RotationX)");
                _storyboard.Children.Add(flip);

                // the logo face appears when the tile is edge-on while opening and goes while closing
                var face = new DoubleAnimationUsingKeyFrames();
                face.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = 0 });
                face.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = open + Half, Value = 1 });
                face.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = close + Half, Value = 0 });
                face.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = cycle, Value = 0 });
                Storyboard.SetTarget(face, front);
                Storyboard.SetTargetProperty(face, "Opacity");
                _storyboard.Children.Add(face);
            }

            if (wasRunning)
                UpdateState();
        }

        private static void AddTurn(DoubleAnimationUsingKeyFrames flip, TimeSpan start, double direction)
        {
            flip.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = start, Value = 0 });
            flip.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = start + Half,
                Value = 90 * direction,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseIn },
            });
            flip.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = start + Half + TimeSpan.FromMilliseconds(1), Value = -90 * direction });
            flip.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = start + Half + Half,
                Value = 0,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut },
            });
        }

        private void UpdateState()
        {
            if (IsActive && IsLoaded())
            {
                if (_running)
                    return;
                _running = true;
                try { _storyboard.Begin(); } catch (Exception) { _running = false; }
            }
            else
            {
                StopAnimation();
            }
        }

        private bool IsLoaded()
            => VisualTreeHelper.GetParent(this) != null;

        private void StopAnimation()
        {
            if (!_running)
                return;
            _running = false;
            try { _storyboard.Stop(); } catch (Exception) { }
        }
    }
}
