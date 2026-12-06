using System.Diagnostics;
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace DanzFlyout
{
    /// <summary>
    /// Owns the WPF visualizer elements, themes, and frame rendering.
    /// All methods must be called from the WPF UI thread.
    /// </summary>
    public sealed class VisualizerRenderer
    {
        private const double TotalVisualizerWidth = 94.0;

        private readonly StackPanel _barsPanel;
        private readonly Canvas _peakCapsCanvas;
        private readonly Canvas _fluidWaveCanvas;
        private readonly VisualizerPhysicsEngine _physics;

        private double[] _barOpacities = Array.Empty<double>();
        private double[] _peakCapHeights = Array.Empty<double>();
        private double[] _peakCapVelocities = Array.Empty<double>();
        private int[] _peakCapHold = Array.Empty<int>();

        private readonly List<Path> _fluidWavePaths = new();
        private readonly List<SolidColorBrush> _fluidWaveBrushes = new();

        private double _fluidWavePhase;
        private double _colorPhase;

        private Color _colorA = Color.FromRgb(59, 130, 246);
        private Color _colorB = Color.FromRgb(239, 68, 68);

        private Color _adaptivePrimary = Color.FromRgb(56, 189, 248);
        private Color _adaptiveSecondary = Color.FromRgb(94, 234, 212);

        public VisualizerRenderer(
            StackPanel barsPanel,
            Canvas peakCapsCanvas,
            Canvas fluidWaveCanvas,
            VisualizerPhysicsEngine physics)
        {
            _barsPanel = barsPanel;
            _peakCapsCanvas = peakCapsCanvas;
            _fluidWaveCanvas = fluidWaveCanvas;
            _physics = physics;
        }

        public void SetAdaptivePalette(Color primary, Color secondary)
        {
            _adaptivePrimary = primary;
            _adaptiveSecondary = secondary;
        }

        public void RebuildBars(int requestedCount, string style)
        {
            _barsPanel.Children.Clear();
            _peakCapsCanvas.Children.Clear();
            _fluidWaveCanvas.Children.Clear();

            _fluidWavePaths.Clear();
            _fluidWaveBrushes.Clear();

            bool isBottom = style == "BottomBars";
            bool isFluidWave = style == "FluidWave";

            int count = isFluidWave
                ? Math.Clamp(requestedCount, 4, 24)
                : Math.Clamp(requestedCount, 4, 48);

            _barsPanel.Width = TotalVisualizerWidth;
            _barsPanel.VerticalAlignment = isBottom
                ? VerticalAlignment.Bottom
                : VerticalAlignment.Center;

            _barsPanel.Margin = isBottom
                ? new Thickness(0, 0, 0, 1)
                : new Thickness(0);

            _barsPanel.Opacity = isFluidWave ? 0.0 : 1.0;
            _peakCapsCanvas.Opacity = isFluidWave ? 0.0 : 1.0;
            _fluidWaveCanvas.Opacity = isFluidWave ? 1.0 : 0.0;

            _physics.Resize(count);

            _barOpacities = new double[count];
            _peakCapHeights = new double[count];
            _peakCapVelocities = new double[count];
            _peakCapHold = new int[count];

            if (isFluidWave)
            {
                const int sampleCount = 34;

                for (int i = 0; i < count; i++)
                {
                    double layer = count <= 1
                        ? 0.0
                        : (double)i / (count - 1);

                    var points = new PointCollection(sampleCount);

                    for (int s = 0; s < sampleCount; s++)
                        points.Add(new Point(0, 0));

                    var polySegment = new PolyLineSegment(points, true);

                    var figure = new PathFigure
                    {
                        IsClosed = false,
                        IsFilled = false,
                        StartPoint = new Point(0, 0)
                    };

                    figure.Segments.Add(polySegment);

                    var geometry = new PathGeometry();
                    geometry.Figures.Add(figure);

                    var brush = new SolidColorBrush(
                        Color.FromRgb(124, 140, 255));

                    var path = new Path
                    {
                        Data = geometry,
                        Fill = null,
                        Stroke = brush,
                        StrokeThickness = 0.65 + ((1.0 - layer) * 0.45),
                        Opacity = 0.12 + ((1.0 - layer) * 0.88),
                        StrokeLineJoin = PenLineJoin.Round,
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round,
                        Effect = new DropShadowEffect
                        {
                            BlurRadius = 4.5,
                            ShadowDepth = 0,
                            Opacity = 0.35,
                            Color = Color.FromRgb(124, 140, 255)
                        }
                    };

                    _fluidWaveCanvas.Children.Add(path);
                    _fluidWavePaths.Add(path);
                    _fluidWaveBrushes.Add(brush);
                }

                ApplyCurrentTheme();
                return;
            }

            double slotWidth = TotalVisualizerWidth / count;
            double barWidth = Math.Clamp(slotWidth * 0.62, 1.2, 3.5);
            double horizontalMargin =
                Math.Max(0.4, (slotWidth - barWidth) / 2.0);

            for (int i = 0; i < count; i++)
            {
                CornerRadius barRadius;

                if (i == 0)
                    barRadius = new CornerRadius(99, 0.8, 0.8, 99);
                else if (i == count - 1)
                    barRadius = new CornerRadius(0.8, 99, 99, 0.8);
                else
                    barRadius = new CornerRadius(0.8);

                var bar = new Border
                {
                    Width = barWidth,
                    Height = 3.0,
                    CornerRadius = barRadius,
                    Margin = new Thickness(
                        horizontalMargin, 0, horizontalMargin, 0),
                    Opacity = 0.0,
                    VerticalAlignment = isBottom
                        ? VerticalAlignment.Bottom
                        : VerticalAlignment.Center,
                    Effect = new DropShadowEffect
                    {
                        BlurRadius = 5,
                        ShadowDepth = 0,
                        Opacity = 0.35,
                        Color = Color.FromRgb(94, 234, 212)
                    }
                };

                _barsPanel.Children.Add(bar);

                var cap = new Border
                {
                    Width = barWidth,
                    Height = 1.2,
                    CornerRadius = new CornerRadius(0.6),
                    Background = new SolidColorBrush(Colors.White),
                    Opacity = 0.0,
                    IsHitTestVisible = false
                };

                _peakCapsCanvas.Children.Add(cap);

                Canvas.SetLeft(
                    cap,
                    (i * slotWidth) + horizontalMargin);
            }

            ApplyCurrentTheme();
        }

        public void ApplyCurrentTheme()
        {
            try
            {
                _colorA = (Color)ColorConverter.ConvertFromString(
                    SettingsConfig.Current.DynamicColorA);

                _colorB = (Color)ColorConverter.ConvertFromString(
                    SettingsConfig.Current.DynamicColorB);
            }
            catch
            {
                _colorA = Color.FromRgb(59, 130, 246);
                _colorB = Color.FromRgb(239, 68, 68);
            }

            if (SettingsConfig.Current.VisualizerStyle == "FluidWave")
            {
                ApplyFluidWaveTheme();
                return;
            }

            int count = _barsPanel.Children.Count;

            if (count == 0)
                return;

            string theme = SettingsConfig.Current.VisualizerTheme;

            if (theme == "Adaptive")
            {
                Color wing = EnsureTaskbarVibrancy(_adaptivePrimary);
                Color centerColor = EnsureTaskbarVibrancy(_adaptiveSecondary);

                int center = count / 2;

                for (int i = 0; i < count; i++)
                {
                    if (_barsPanel.Children[i] is not Border bar)
                        continue;

                    double dist =
                        (double)Math.Abs(i - center) / Math.Max(1, center);

                    double blend = (1.0 - Math.Cos(dist * Math.PI)) / 2.0;

                    byte r = (byte)(
                        centerColor.R + (wing.R - centerColor.R) * blend);

                    byte g = (byte)(
                        centerColor.G + (wing.G - centerColor.G) * blend);

                    byte b = (byte)(
                        centerColor.B + (wing.B - centerColor.B) * blend);

                    var barColor = Color.FromRgb(r, g, b);

                    bar.Background = new SolidColorBrush(barColor);

                    if (bar.Effect is DropShadowEffect glow)
                    {
                        glow.Color = barColor;
                        glow.Opacity = 0.55;
                    }
                }
            }
            else if (theme != "Dynamic")
            {
                Color chosenColor = theme switch
                {
                    "Magenta" => Color.FromRgb(255, 75, 110),
                    "Neon Blue" => Color.FromRgb(96, 165, 250),
                    "Amber" => Color.FromRgb(251, 191, 36),
                    "Custom" => (Color)ColorConverter.ConvertFromString(
                        SettingsConfig.Current.CustomHexColor),
                    _ => Color.FromRgb(94, 234, 212)
                };

                SetVisualizerColor(chosenColor);
            }
        }

        private void ApplyFluidWaveTheme()
        {
            Color primary;
            Color secondary;

            if (SettingsConfig.Current.VisualizerTheme == "Adaptive")
            {
                primary = EnsureTaskbarVibrancy(_adaptivePrimary);
                secondary = EnsureTaskbarVibrancy(_adaptiveSecondary);
            }
            else if (SettingsConfig.Current.VisualizerTheme == "Dynamic")
            {
                primary = EnsureTaskbarVibrancy(_colorA);
                secondary = EnsureTaskbarVibrancy(_colorB);
            }
            else
            {
                primary = SettingsConfig.Current.VisualizerTheme switch
                {
                    "Magenta" => Color.FromRgb(255, 75, 110),
                    "Neon Blue" => Color.FromRgb(96, 165, 250),
                    "Amber" => Color.FromRgb(251, 191, 36),
                    "Custom" => (Color)ColorConverter.ConvertFromString(
                        SettingsConfig.Current.CustomHexColor),
                    _ => Color.FromRgb(94, 234, 212)
                };

                secondary = primary;
            }

            int count = _fluidWavePaths.Count;

            for (int i = 0; i < count; i++)
            {
                double t = count <= 1
                    ? 0.0
                    : (double)i / (count - 1);

                double centerWeight =
                    1.0 - Math.Abs((t * 2.0) - 1.0);

                byte r = (byte)(
                    secondary.R + (primary.R - secondary.R) * centerWeight);

                byte g = (byte)(
                    secondary.G + (primary.G - secondary.G) * centerWeight);

                byte b = (byte)(
                    secondary.B + (primary.B - secondary.B) * centerWeight);

                var color = Color.FromRgb(r, g, b);

                _fluidWaveBrushes[i].Color = color;

                if (_fluidWavePaths[i].Effect is DropShadowEffect glow)
                    glow.Color = color;
            }
        }

        private static Color EnsureTaskbarVibrancy(Color color)
        {
            AccentExtractor.RgbToHsv(
                color.R, color.G, color.B,
                out float h, out float s, out float v);

            if (v < 0.82f)
                v = 0.85f;

            return AccentExtractor.HsvToRgb(h, s, v);
        }

        public void Render(
            float dt,
            double sensitivity,
            float[] fft,
            bool isFluidWave,
            bool isDynamic,
            bool isPeakCapsMode)
        {
            // Dynamic animation must only run when the selected theme is Dynamic.
            // This prevents stale animation state from overriding Custom and preset colors.
            bool useDynamicColors = isDynamic &&
                string.Equals(
                    SettingsConfig.Current.VisualizerTheme,
                    "Dynamic",
                    StringComparison.Ordinal);

            if (useDynamicColors)
                _colorPhase += 0.035;

            if (isFluidWave)
            {
                RenderFluidWave(dt, sensitivity, useDynamicColors, fft);
                return;
            }

            float[] barHeights = _physics.BarHeights;
            int count = _barsPanel.Children.Count;

            if (count != barHeights.Length)
                return;

            const double maxBarHeight = 22.0;
            const double minBarHeight = 3.0;

            for (int i = 0; i < count; i++)
            {
                if (_barsPanel.Children[i] is not Border bar)
                    continue;

                float currentSpringHeight = barHeights[i];

                double targetHeight = minBarHeight +
                    (currentSpringHeight * sensitivity *
                     (maxBarHeight - minBarHeight));

                targetHeight = Math.Clamp(
                    targetHeight,
                    minBarHeight,
                    maxBarHeight * 1.2);

                bar.Height = targetHeight;

                double targetOpacity =
                    currentSpringHeight > 0.03f ? 1.0 : 0.0;

                double currentOpacity = _barOpacities[i];

                if (targetOpacity > currentOpacity)
                    currentOpacity = Math.Min(
                        targetOpacity, currentOpacity + 0.15);
                else
                    currentOpacity = Math.Max(
                        targetOpacity, currentOpacity - 0.25);

                _barOpacities[i] = currentOpacity;
                bar.Opacity = currentOpacity;

                if (_peakCapsCanvas.Children.Count > i &&
                    _peakCapsCanvas.Children[i] is Border cap)
                {
                    if (isPeakCapsMode && currentOpacity > 0.0)
                    {
                        if (targetHeight >= _peakCapHeights[i])
                        {
                            _peakCapHeights[i] = targetHeight;
                            _peakCapVelocities[i] = 0;
                            _peakCapHold[i] = 3;
                        }
                        else if (_peakCapHold[i] > 0)
                        {
                            _peakCapHold[i]--;
                        }
                        else
                        {
                            _peakCapVelocities[i] += 0.45;

                            _peakCapHeights[i] = Math.Max(
                                minBarHeight,
                                _peakCapHeights[i] - _peakCapVelocities[i]);
                        }

                        cap.Opacity = currentOpacity;

                        Canvas.SetBottom(
                            cap,
                            _peakCapHeights[i] + 1.2);
                    }
                    else
                    {
                        cap.Opacity = 0.0;
                    }
                }

                if (useDynamicColors && currentOpacity > 0.0)
                {
                    double t = (
                        Math.Sin(_colorPhase + (i * 0.14)) + 1.0) / 2.0;

                    byte r = (byte)(
                        _colorA.R + (_colorB.R - _colorA.R) * t);

                    byte g = (byte)(
                        _colorA.G + (_colorB.G - _colorA.G) * t);

                    byte b = (byte)(
                        _colorA.B + (_colorB.B - _colorA.B) * t);

                    var dynamicColor = Color.FromRgb(r, g, b);

                    if (bar.Background is SolidColorBrush dynamicBrush)
                        dynamicBrush.Color = dynamicColor;
                    else
                        bar.Background = new SolidColorBrush(dynamicColor);

                    if (bar.Effect is DropShadowEffect barGlow)
                        barGlow.Color = dynamicColor;
                }
            }
        }

        private void RenderFluidWave(
            float dt,
            double sensitivity,
            bool isDynamic,
            float[] fft)
        {
            if (_fluidWavePaths.Count == 0)
                return;

            double width = _fluidWaveCanvas.ActualWidth > 0
                ? _fluidWaveCanvas.ActualWidth
                : TotalVisualizerWidth;

            double height = _fluidWaveCanvas.ActualHeight > 0
                ? _fluidWaveCanvas.ActualHeight
                : 54.0;

            double centerY = height * 0.5;

            float[] barHeights = _physics.BarHeights;
            float kickEnvelope = _physics.KickEnvelope;
            float snareEnvelope = _physics.SnareEnvelope;
            float visualPeakReference = _physics.VisualPeakReference;

            _fluidWavePhase += dt * (
                1.80 + (kickEnvelope * 2.15) + (snareEnvelope * 0.45));

            int layerCount = _fluidWavePaths.Count;
            const int sampleCount = 34;

            for (int layer = 0; layer < layerCount; layer++)
            {
                var path = _fluidWavePaths[layer];

                if (path.Data is not PathGeometry geometry ||
                    geometry.Figures.Count == 0)
                    continue;

                var figure = geometry.Figures[0];

                if (figure.Segments.Count == 0 ||
                    figure.Segments[0] is not PolyLineSegment segment)
                    continue;

                double layerT = layerCount <= 1
                    ? 0.0
                    : (double)layer / (layerCount - 1);

                double centerWeight =
                    1.0 - Math.Abs((layerT * 2.0) - 1.0);

                float spring = layer < barHeights.Length
                    ? barHeights[layer]
                    : 0f;

                double beatBoost = Math.Clamp(
                    (kickEnvelope - 0.08) * 2.2, 0.0, 1.0);

                double amplitude =
                    (2.4 + (spring * 17.0 * sensitivity)) *
                    (0.55 + (centerWeight * 0.45));

                amplitude += beatBoost * (5.0 + centerWeight * 8.0);
                amplitude += snareEnvelope * (1.5 + centerWeight * 2.5);

                double phase = _fluidWavePhase + (layer * 0.17);
                double frequency =
                    1.05 + (centerWeight * 0.75) + (layerT * 0.12);

                figure.StartPoint = new Point(0, centerY);

                var points = segment.Points;

                for (int sample = 0; sample < sampleCount; sample++)
                {
                    double t = (double)sample / (sampleCount - 1);
                    double x = t * (width - 1.0);

                    int bin = Math.Clamp(
                        2 + (int)(t * 150.0),
                        0,
                        fft.Length - 1);

                    float spectral = fft[bin];

                    double normalized = Clamp01(
                        spectral / Math.Max(visualPeakReference, 1e-5f));

                    double smoothEnergy = 0.24 + (normalized * 1.55);

                    double primary = Math.Sin(
                        (t * Math.PI * 2.0 * frequency) + phase);

                    double harmonic = Math.Sin(
                        (t * Math.PI * 2.0 * (frequency * 2.35))
                        - phase * 0.72);

                    double envelope = Math.Sin(Math.PI * t);

                    double rawYOffset =
                        (primary * 0.72 + harmonic * 0.28) *
                        amplitude *
                        smoothEnergy *
                        (0.25 + (0.75 * envelope));

                    double maxRoom = Math.Max(2.0, centerY - 2.0);
                    double threshold = maxRoom * 0.65;
                    double absVal = Math.Abs(rawYOffset);

                    double yOffset;

                    if (absVal <= threshold)
                    {
                        yOffset = rawYOffset;
                    }
                    else
                    {
                        double excess = absVal - threshold;
                        double headroom = maxRoom - threshold;

                        double compressed = threshold +
                            (headroom * Math.Tanh(excess / headroom));

                        yOffset = Math.Sign(rawYOffset) * compressed;
                    }

                    if (sample < points.Count)
                        points[sample] = new Point(x, centerY - yOffset);
                }

                path.Opacity = 0.16 + (centerWeight * 0.84);

                if (isDynamic)
                {
                    double colorT = (
                        Math.Sin(_colorPhase + layerT * Math.PI) + 1.0) / 2.0;

                    byte r = (byte)(
                        _colorA.R + (_colorB.R - _colorA.R) * colorT);

                    byte g = (byte)(
                        _colorA.G + (_colorB.G - _colorA.G) * colorT);

                    byte b = (byte)(
                        _colorA.B + (_colorB.B - _colorA.B) * colorT);

                    var dynamicColor = Color.FromRgb(r, g, b);

                    // Reuse the existing brush instead of allocating one
                    // for every layer on every frame.
                    _fluidWaveBrushes[layer].Color = dynamicColor;

                    if (path.Effect is DropShadowEffect glow)
                        glow.Color = dynamicColor;
                }
            }
        }

        public void SetVisualizerColor(Color color)
        {
            if (SettingsConfig.Current.VisualizerStyle == "FluidWave")
            {
                for (int i = 0; i < _fluidWavePaths.Count; i++)
                {
                    _fluidWaveBrushes[i].Color = color;

                    if (_fluidWavePaths[i].Effect is DropShadowEffect glow)
                        glow.Color = color;
                }

                return;
            }

            var brush = new SolidColorBrush(color);

            foreach (var child in _barsPanel.Children)
            {
                if (child is not Border bar)
                    continue;

                bar.Background = brush;

                if (bar.Effect is DropShadowEffect glow)
                    glow.Color = color;
            }
        }

        private static float Clamp01(float value)
        {
            return Math.Clamp(value, 0f, 1f);
        }
    }
}
