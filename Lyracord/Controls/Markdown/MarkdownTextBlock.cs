// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using Microsoft.Toolkit.Uwp.UI.Helpers;
using Unicord.Universal.Controls.Markdown.Render;
using Windows.Foundation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Unicord.Universal.Controls
{
    /// <summary>
    /// An efficient and extensible control that can parse and render markdown.
    /// </summary>
    public sealed partial class MarkdownTextBlock : Control, ILinkRegister, IImageResolver, ICodeBlockResolver
    {
        private static ThemeListener _sharedThemeListener;
        private static event Action SharedThemeChanged;

        private static void EnsureSharedThemeListener()
        {
            if (_sharedThemeListener == null)
            {
                _sharedThemeListener = new ThemeListener();
                _sharedThemeListener.ThemeChanged += _ => SharedThemeChanged?.Invoke();
            }
        }

        internal static ApplicationTheme CurrentApplicationTheme
            => _sharedThemeListener?.CurrentTheme ?? Application.Current.RequestedTheme;

        private long _fontSizePropertyToken;
        private long _backgroundPropertyToken;
        private long _borderBrushPropertyToken;
        private long _borderThicknessPropertyToken;
        private long _characterSpacingPropertyToken;
        private long _fontFamilyPropertyToken;
        private long _fontStretchPropertyToken;
        private long _fontStylePropertyToken;
        private long _fontWeightPropertyToken;
        private long _foregroundPropertyToken;
        private long _paddingPropertyToken;
        private long _requestedThemePropertyToken;
        private bool _callbacksRegistered;
        private bool _isDirty = true;
        private TextBlock _fastTextBlock;

        /// <summary>
        /// Initializes a new instance of the <see cref="MarkdownTextBlock"/> class.
        /// </summary>
        public MarkdownTextBlock()
        {
            // Set our style.
            DefaultStyleKey = typeof(MarkdownTextBlock);

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnSharedThemeChanged()
        {
            _isDirty = true;
            InvalidateMeasure();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            EnsureSharedThemeListener();
            SharedThemeChanged -= OnSharedThemeChanged;
            SharedThemeChanged += OnSharedThemeChanged;

            if (!_callbacksRegistered)
            {
                _callbacksRegistered = true;

                // Register for property callbacks that are owned by our parent class.
                _fontSizePropertyToken = RegisterPropertyChangedCallback(FontSizeProperty, OnPropertyChanged);
                _backgroundPropertyToken = RegisterPropertyChangedCallback(BackgroundProperty, OnPropertyChanged);
                _borderBrushPropertyToken = RegisterPropertyChangedCallback(BorderBrushProperty, OnPropertyChanged);
                _borderThicknessPropertyToken = RegisterPropertyChangedCallback(BorderThicknessProperty, OnPropertyChanged);
                _characterSpacingPropertyToken = RegisterPropertyChangedCallback(CharacterSpacingProperty, OnPropertyChanged);
                _fontFamilyPropertyToken = RegisterPropertyChangedCallback(FontFamilyProperty, OnPropertyChanged);
                _fontStretchPropertyToken = RegisterPropertyChangedCallback(FontStretchProperty, OnPropertyChanged);
                _fontStylePropertyToken = RegisterPropertyChangedCallback(FontStyleProperty, OnPropertyChanged);
                _fontWeightPropertyToken = RegisterPropertyChangedCallback(FontWeightProperty, OnPropertyChanged);
                _foregroundPropertyToken = RegisterPropertyChangedCallback(ForegroundProperty, OnPropertyChanged);
                _paddingPropertyToken = RegisterPropertyChangedCallback(PaddingProperty, OnPropertyChanged);
                _requestedThemePropertyToken = RegisterPropertyChangedCallback(RequestedThemeProperty, OnPropertyChanged);
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            UnhookListeners();
            SharedThemeChanged -= OnSharedThemeChanged;

            if (_callbacksRegistered)
            {
                _callbacksRegistered = false;

                UnregisterPropertyChangedCallback(FontSizeProperty, _fontSizePropertyToken);
                UnregisterPropertyChangedCallback(BackgroundProperty, _backgroundPropertyToken);
                UnregisterPropertyChangedCallback(BorderBrushProperty, _borderBrushPropertyToken);
                UnregisterPropertyChangedCallback(BorderThicknessProperty, _borderThicknessPropertyToken);
                UnregisterPropertyChangedCallback(CharacterSpacingProperty, _characterSpacingPropertyToken);
                UnregisterPropertyChangedCallback(FontFamilyProperty, _fontFamilyPropertyToken);
                UnregisterPropertyChangedCallback(FontStretchProperty, _fontStretchPropertyToken);
                UnregisterPropertyChangedCallback(FontStyleProperty, _fontStylePropertyToken);
                UnregisterPropertyChangedCallback(FontWeightProperty, _fontWeightPropertyToken);
                UnregisterPropertyChangedCallback(ForegroundProperty, _foregroundPropertyToken);
                UnregisterPropertyChangedCallback(PaddingProperty, _paddingPropertyToken);
                UnregisterPropertyChangedCallback(RequestedThemeProperty, _requestedThemePropertyToken);
            }
        }

        /// <inheritdoc />
        protected override void OnApplyTemplate()
        {
            EnsureSharedThemeListener();

            // Grab our root
            _rootElement = GetTemplateChild("RootElement") as Border;
            _isDirty = true;
            InvalidateMeasure();
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            if (_rootElement == null)
                ApplyTemplate();

            if (_isDirty && _rootElement != null)
            {
                _isDirty = false;
                RenderMarkdown();
            }

            return base.MeasureOverride(availableSize);
        }
    }
}