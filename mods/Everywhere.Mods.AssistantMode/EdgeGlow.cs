using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using SkiaSharp;

namespace Everywhere.Mods.AssistantMode;

/// <summary>
/// Draws an animated glow along all four edges of its bounds, signalling that the whole screen is the
/// current context. The animation runs on the compositor clock while the control is attached and
/// <see cref="IsActive"/> is true; no frame tick crosses back to the UI thread.
/// </summary>
public sealed class EdgeGlow : Control
{
    /// <summary>
    /// Defines the <see cref="IsActive"/> property.
    /// </summary>
    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<EdgeGlow, bool>(nameof(IsActive));

    /// <summary>
    /// Defines the <see cref="Color"/> property.
    /// </summary>
    public static readonly StyledProperty<Color> ColorProperty =
        AvaloniaProperty.Register<EdgeGlow, Color>(nameof(Color), Colors.DodgerBlue);

    /// <summary>
    /// Defines the <see cref="Thickness"/> property.
    /// </summary>
    public static readonly StyledProperty<double> ThicknessProperty =
        AvaloniaProperty.Register<EdgeGlow, double>(nameof(Thickness), 38d);

    /// <summary>
    /// Gets or sets whether the glow animates. An inactive glow draws nothing.
    /// </summary>
    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    /// <summary>
    /// Gets or sets the base color. Two companion hues are derived from it so the glow follows the accent color.
    /// </summary>
    public Color Color
    {
        get => GetValue(ColorProperty);
        set => SetValue(ColorProperty, value);
    }

    /// <summary>
    /// Gets or sets the glow falloff distance in device-independent pixels.
    /// </summary>
    public double Thickness
    {
        get => GetValue(ThicknessProperty);
        set => SetValue(ThicknessProperty, value);
    }

    private CompositionCustomVisual? _visual;

    static EdgeGlow()
    {
        IsHitTestVisibleProperty.OverrideDefaultValue<EdgeGlow>(false);
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (ElementComposition.GetElementVisual(this)?.Compositor is not { } compositor) return;

        _visual = compositor.CreateCustomVisual(new Handler());
        ElementComposition.SetElementChildVisual(this, _visual);
        UpdateSize();
        SendState();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _visual?.SendHandlerMessage(Handler.DisposeMessage);
        ElementComposition.SetElementChildVisual(this, null);
        _visual = null;
        base.OnDetachedFromVisualTree(e);
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty) UpdateSize();
        else if (change.Property == IsActiveProperty || change.Property == ColorProperty || change.Property == ThicknessProperty) SendState();
    }

    private void UpdateSize()
    {
        if (_visual is null) return;
        _visual.Size = new Vector(Bounds.Width, Bounds.Height);
    }

    private void SendState()
    {
        if (_visual is null) return;

        var hsv = Color.ToHsv();
        _visual.SendHandlerMessage(
            new GlowState(
                IsActive,
                Color,
                new HsvColor(hsv.A, (hsv.H + 70d) % 360d, hsv.S, hsv.V).ToRgb(),
                new HsvColor(hsv.A, (hsv.H + 200d) % 360d, hsv.S, hsv.V).ToRgb(),
                (float)Thickness));
    }

    private sealed record GlowState(bool IsActive, Color Primary, Color Secondary, Color Tertiary, float Thickness);

    /// <summary>
    /// Owns the runtime effect on the compositor thread. Messages, ticks and draws are serialized by the
    /// compositor, so the effect and its uniforms need no synchronization.
    /// </summary>
    private sealed class Handler : CompositionCustomVisualHandler
    {
        public static readonly object DisposeMessage = new();

        // Sample a cyclic gradient by distance along the perimeter. Inner pixels never run the
        // shader. A polynomial fade reaches zero exactly at the inner edge of each strip.
        private const string Source =
            """
            uniform float2 u_size;
            uniform float u_phase;
            uniform float u_thickness;
            uniform half4 u_c0;
            uniform half4 u_c1;
            uniform half4 u_c2;

            half3 palette(float t) {
                if (t < 1.0) return mix(u_c0.rgb, u_c1.rgb, half(t));
                if (t < 2.0) return mix(u_c1.rgb, u_c2.rgb, half(t - 1.0));
                return mix(u_c2.rgb, u_c0.rgb, half(t - 2.0));
            }

            half4 main(float2 p) {
                float2 edge = min(p, u_size - p);
                float d = min(edge.x, edge.y);
                float w = u_size.x;
                float h = u_size.y;
                float perimeter = 2.0 * (w + h);
                float distance = edge.x < edge.y
                    ? (p.x < w * 0.5 ? perimeter - p.y : w + p.y)
                    : (p.y < h * 0.5 ? p.x : w + h + w - p.x);
                float t = fract(distance / perimeter - u_phase);
                float wave = abs(fract(t * 3.0) - 0.5);
                float fade = max(0.0, 1.0 - d * (1.0 + wave) / u_thickness);
                half rim = half(1.0 - smoothstep(0.0, 3.5, d));
                half alpha = half(fade * fade * 0.78) + rim * 0.22;
                half3 color = mix(palette(t * 3.0), half3(1.0), rim * 0.52);
                return half4(color * alpha, alpha);
            }
            """;

        private GlowState? _state;
        private TimeSpan _lastFrame;
        private SKRuntimeEffect? _effect;
        private bool _hasShaderError;
        private bool _needsUniforms = true;
        private Vector _lastSize;
        private SKRuntimeEffectUniforms? _uniforms;
        private readonly SKPaint _paint = new() { IsDither = true };
        private readonly float[] _pair = new float[2];
        private readonly float[] _quad = new float[4];

        public override void OnMessage(object message)
        {
            if (ReferenceEquals(message, DisposeMessage))
            {
                _state = null;
                _uniforms?.Dispose();
                _effect?.Dispose();
                _paint.Dispose();
                _uniforms = null;
                _effect = null;
                return;
            }

            if (message is not GlowState state) return;

            if (_state == state) return;
            _state = state;
            _needsUniforms = true;
            Invalidate();
            if (state.IsActive) RegisterForNextAnimationFrameUpdate();
        }

        public override void OnAnimationFrameUpdate()
        {
            if (_state is not { IsActive: true } state || _hasShaderError) return;

            // The light moves slowly. Decouple its refresh rate from high-refresh displays.
            if ((CompositionNow - _lastFrame).TotalMilliseconds >= 30)
            {
                _lastFrame = CompositionNow;
                var size = EffectiveSize;
                var band = Math.Min(state.Thickness, Math.Min(size.X, size.Y) * 0.5);
                Invalidate(new Rect(0, 0, size.X, band));
                Invalidate(new Rect(0, size.Y - band, size.X, band));
                Invalidate(new Rect(0, band, band, size.Y - 2 * band));
                Invalidate(new Rect(size.X - band, band, band, size.Y - 2 * band));
            }

            RegisterForNextAnimationFrameUpdate();
        }

        public override void OnRender(ImmediateDrawingContext context)
        {
            var size = EffectiveSize;
            if (_state is not { IsActive: true } state || size.X <= 0 || size.Y <= 0) return;
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;

            using var lease = feature.Lease();
            if (lease.CurrentOpacity <= 0.001 || EnsureEffect() is not { } effect || _uniforms is not { } uniforms) return;

            if (_needsUniforms || _lastSize != size)
            {
                SetPair(uniforms, "u_size", (float)size.X, (float)size.Y);
                uniforms["u_thickness"] = state.Thickness;
                SetColor(uniforms, "u_c0", state.Primary);
                SetColor(uniforms, "u_c1", state.Secondary);
                SetColor(uniforms, "u_c2", state.Tertiary);
                _lastSize = size;
                _needsUniforms = false;
            }

            uniforms["u_phase"] = (float)(CompositionNow.TotalSeconds / 8d % 1d);
            using var shader = effect.ToShader(uniforms);
            _paint.Shader = shader;
            _paint.Color = SKColors.White.WithAlpha((byte)Math.Round(255 * lease.CurrentOpacity));
            var canvas = lease.SkCanvas;
            var width = (float)size.X;
            var height = (float)size.Y;
            var band = Math.Min(state.Thickness, Math.Min(width, height) * 0.5f);
            canvas.DrawRect(0, 0, width, band, _paint);
            canvas.DrawRect(0, height - band, width, band, _paint);
            canvas.DrawRect(0, band, band, height - 2 * band, _paint);
            canvas.DrawRect(width - band, band, band, height - 2 * band, _paint);
            _paint.Shader = null;
        }

        private SKRuntimeEffect? EnsureEffect()
        {
            if (_effect is not null || _hasShaderError) return _effect;

            _effect = SKRuntimeEffect.CreateShader(Source, out var errors);
            if (_effect is null)
            {
                _hasShaderError = true;
                Serilog.Log.Warning("Assistant mode edge glow shader failed to compile: {Errors}", errors);
                return null;
            }

            _uniforms = new SKRuntimeEffectUniforms(_effect);
            return _effect;
        }

        private void SetPair(SKRuntimeEffectUniforms uniforms, string name, float x, float y)
        {
            _pair[0] = x;
            _pair[1] = y;
            uniforms[name] = _pair;
        }

        private void SetColor(SKRuntimeEffectUniforms uniforms, string name, Color color)
        {
            _quad[0] = color.R / 255f;
            _quad[1] = color.G / 255f;
            _quad[2] = color.B / 255f;
            _quad[3] = 1f;
            uniforms[name] = _quad;
        }
    }
}
