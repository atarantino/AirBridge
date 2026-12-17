using System.Drawing.Drawing2D;
using AirBridge.Core;

namespace AirBridge.App;

public sealed class ReceiverSelectionChangedEventArgs(string receiverId, bool selected) : EventArgs
{
    public string ReceiverId { get; } = receiverId;
    public bool Selected { get; } = selected;
}

public sealed class ReceiverVolumeChangedEventArgs(string receiverId, int volume) : EventArgs
{
    public string ReceiverId { get; } = receiverId;
    public int Volume { get; } = volume;
}

public sealed class ReceiverAlignmentTrimChangedEventArgs(string receiverId, int milliseconds) : EventArgs
{
    public string ReceiverId { get; } = receiverId;
    public int Milliseconds { get; } = milliseconds;
}

public sealed class ReceiverActionEventArgs(string receiverId) : EventArgs
{
    public string ReceiverId { get; } = receiverId;
}

/// <summary>Owner-drawn, keyboard-accessible AirPlay-inspired receiver row.</summary>
public sealed class ReceiverRowControl : UserControl
{
    private readonly OwnerDrawnSlider _volume = new() { Anchor = AnchorStyles.Top | AnchorStyles.Right };
    private readonly PillButton _action = new() { Anchor = AnchorStyles.Top | AnchorStyles.Right, Width = 76, Height = 32 };
    private readonly PillButton _sleep = new() { Anchor = AnchorStyles.Top | AnchorStyles.Right, Text = "Sleep", Quiet = true, Width = 68, Height = 32, Visible = false };
    private readonly PillButton _trimDown = new() { Text = "-", Quiet = true, Width = 26, Height = 24 };
    private readonly PillButton _trimUp = new() { Text = "+", Quiet = true, Width = 26, Height = 24 };
    private readonly Label _trimValue = new() { AutoSize = false, Text = "Sync 0 ms", TextAlign = ContentAlignment.MiddleCenter, BackColor = Color.Transparent };
    private readonly System.Windows.Forms.Timer _hoverTimer = new() { Interval = 15 };
    private readonly System.Windows.Forms.Timer _equalizerTimer = new() { Interval = 90 };
    private readonly System.Windows.Forms.Timer _heightTimer = new() { Interval = 15 };
    private readonly ToolTip _toolTip = new();
    private ThemePalette _palette = ThemePalette.Current();
    private ReceiverInfo? _receiver;
    private StreamState _streamState;
    private string? _detail;
    private bool _selected;
    private bool _compact;
    private bool _compactStreamActive;
    private bool _dashboardStreamActive;
    private bool _hovered;
    private float _hoverAlpha;
    private int _equalizerFrame;
    private enum AnimationKind { None, Equalizer, PendingSpinner }

    // Area the last paint drew animated content into (equalizer bars or the
    // pending spinner). Animation frames repaint only this area, not the row.
    private Rectangle _animationBounds;
    internal Rectangle AnimationBounds => _animationBounds;
    private AnimationKind _animationKind;
    private Point _equalizerOrigin;
    private Rectangle _spinnerBounds;
    private bool _canFastPaintAnimation;
    private Font? _cachedIconFont;
    private Font? _cachedNameFont;
    private Font? _cachedSecondaryFont;
    private float _cachedFontTextScale;
    private bool _cachedFontCompact;
    private SolidBrush? _cachedBackgroundBrush;
    private Color _cachedBackgroundColor;
    private SolidBrush? _cachedAccentBrush;
    private Color _cachedAccentColor;
    private int _heightFrame;
    private int _heightStart;
    private int _heightTarget;
    private int _alignmentTrimMilliseconds;
    private bool _alignmentTrimInitialized;

    public ReceiverRowControl()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable |
                 ControlStyles.SupportsTransparentBackColor, true);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = false;
        Height = 72;
        MinimumSize = new Size(350, 64);
        Margin = new Padding(0, 0, 0, 8);
        TabStop = true;
        AccessibleRole = AccessibleRole.CheckButton;
        AccessibleName = "AirPlay speaker";
        AccessibleDescription = "Press Space or Enter to include this speaker.";
        Cursor = Cursors.Hand;

        _volume.TabIndex = 0;
        _trimDown.TabIndex = 1;
        _trimUp.TabIndex = 2;
        _action.TabIndex = 3;
        _sleep.TabIndex = 4;
        _action.AccessibleName = "Connect speaker";
        _sleep.AccessibleName = "Sleep Apple TV";
        _trimDown.AccessibleName = "Decrease speaker alignment trim by 10 milliseconds";
        _trimDown.AccessibleDescription = "Decreases this speaker's additional delay by 10 milliseconds.";
        _trimUp.AccessibleName = "Increase speaker alignment trim by 10 milliseconds";
        _trimUp.AccessibleDescription = "Increases this speaker's additional delay by 10 milliseconds.";
        _trimValue.AccessibleName = "Speaker alignment trim";
        _trimValue.Font = UiGeometry.UiFont(8F, FontStyle.Bold);
        _trimDown.TransparentQuiet = true;
        _trimUp.TransparentQuiet = true;
        _action.TransparentQuiet = true;
        _sleep.TransparentQuiet = true;
        Controls.AddRange([_volume, _trimDown, _trimValue, _trimUp, _action, _sleep]);
        _toolTip.SetToolTip(_sleep, "Sleep Apple TV");

        _volume.ValueCommitted += (_, _) => CommitVolume();
        _trimDown.Click += (_, _) => AdjustAlignmentTrim(-10);
        _trimUp.Click += (_, _) => AdjustAlignmentTrim(10);
        _action.Click += (_, _) =>
        {
            if (_receiver is null) return;
            if (IsActive) DisconnectRequested?.Invoke(this, new(_receiver.Id));
            else ConnectRequested?.Invoke(this, new(_receiver.Id));
        };
        _sleep.Click += (_, _) =>
        {
            if (_receiver is not null) SleepRequested?.Invoke(this, new(_receiver.Id));
        };
        _hoverTimer.Tick += (_, _) => AnimateHover();
        _equalizerTimer.Tick += (_, _) => AdvanceAnimationFrame();
        _heightTimer.Tick += (_, _) => AnimateHeight();
        ApplyTheme(_palette);
    }

    /// <summary>Uses denser proportions for the narrow tray flyout without changing dashboard rows.</summary>
    public void UseCompactLayout()
    {
        _compact = true;
        MinimumSize = new Size(350, 44);
        Height = UiGeometry.ScaleText(this, 44);
        Margin = new Padding(0, 0, 0, UiGeometry.Scale(this, 6));
        _action.Visible = false;
        _action.TabStop = false;
        _sleep.Text = string.Empty;
        _sleep.IconGlyph = "\uE7E8";
        _sleep.Width = 34;
        _volume.ShowThumbAtRest = false;
        _volume.TrackThickness = 5;
        _volume.HorizontalInset = 0;
        InvalidateAnimationCache();
        PerformLayout();
        UpdateAccessibility();
        Invalidate();
    }

    internal void ApplyTextScale()
    {
        _trimValue.Font = UiGeometry.UiFont(8F, FontStyle.Bold);
        InvalidateAnimationCache();
        if (_compact) UpdateCompactHeight(false);
        else
        {
            Height = UiGeometry.ScaleText(this, 72);
            MinimumSize = new Size(MinimumSize.Width, UiGeometry.ScaleText(this, 64));
        }
        PerformLayout();
        Invalidate(true);
    }

    internal void SetCompactStreamActive(bool active)
    {
        if (_compactStreamActive == active) return;
        _compactStreamActive = active;
        InvalidateAnimationCache();
        UpdateVolumePresentation();
        UpdateAccessibility();
        UpdateCompactHeight(Visible && IsHandleCreated);
        PerformLayout();
        Invalidate();
    }

    internal void SetDashboardStreamActive(bool active)
    {
        if (_dashboardStreamActive == active) return;
        _dashboardStreamActive = active;
        InvalidateAnimationCache();
        UpdateDashboardPresentation();
    }

    public event EventHandler<ReceiverSelectionChangedEventArgs>? SelectionChanged;
    public event EventHandler<ReceiverVolumeChangedEventArgs>? VolumeCommitted;
    public event EventHandler<ReceiverAlignmentTrimChangedEventArgs>? AlignmentTrimChanged;
    public event EventHandler<ReceiverActionEventArgs>? ConnectRequested;
    public event EventHandler<ReceiverActionEventArgs>? DisconnectRequested;
    public event EventHandler<ReceiverActionEventArgs>? SleepRequested;

    public bool IsSelected => _selected;
    public bool IsActive => _streamState is not StreamState.Idle and not StreamState.Failed;
    internal bool IsPendingVisual => IsPendingState(_streamState);

    public void Bind(ReceiverInfo receiver, bool selected = false, int volume = 30, StreamState state = StreamState.Idle, string? detail = null, int alignmentTrimMilliseconds = 0)
    {
        _receiver = receiver;
        AccessibleName = $"{receiver.Name} AirPlay speaker";
        _volume.AccessibleName = $"{receiver.Name} volume";
        _trimDown.AccessibleName = $"Decrease {receiver.Name} alignment trim by 10 milliseconds";
        _trimUp.AccessibleName = $"Increase {receiver.Name} alignment trim by 10 milliseconds";
        _trimValue.AccessibleName = $"{receiver.Name} alignment trim";
        _action.AccessibleName = $"Connect {receiver.Name}";
        _sleep.AccessibleName = $"Sleep {receiver.Name}";
        _sleep.Visible = receiver.SupportsPowerControl;
        _selected = selected;
        _volume.Value = volume;
        InvalidateAnimationCache();
        SetAlignmentTrim(alignmentTrimMilliseconds);
        ApplyPlaybackState(state, detail);
    }

    /// <summary>
    /// Telemetry pushes every row's state once a second, so an unchanged state
    /// returns without the relayout and owner-drawn repaint a change needs.
    /// </summary>
    public void SetPlaybackState(StreamState state, string? detail = null)
    {
        if (state == _streamState && detail == _detail) return;
        ApplyPlaybackState(state, detail);
    }

    private void ApplyPlaybackState(StreamState state, string? detail)
    {
        _streamState = state;
        _detail = detail;
        InvalidateAnimationCache();
        UpdateDashboardPresentation();
        UpdateVolumePresentation();
        _equalizerTimer.Enabled = IsAnimatedState(state) && Visible;
        UpdateAccessibility();
        UpdateCompactHeight(Visible && IsHandleCreated);
        PerformLayout();
        Invalidate();
    }

    public void SetSelected(bool selected)
    {
        if (selected == _selected) return;
        _selected = selected;
        UpdateVolumePresentation();
        UpdateAccessibility();
        UpdateCompactHeight(Visible && IsHandleCreated);
        Invalidate();
    }

    public void SetVolume(int volume)
    {
        if (_volume.IsDragging || _volume.Value == volume) return;
        _volume.Value = volume;
        // The accessible description includes the volume.
        UpdateAccessibility();
    }

    public void ApplyTheme(ThemePalette palette)
    {
        _palette = palette;
        InvalidateAnimationCache();
        BackColor = palette.Surface;
        ForeColor = palette.Text;
        _volume.ApplyTheme(palette);
        _volume.BackColor = Color.Transparent;
        _trimDown.ApplyTheme(palette);
        _trimUp.ApplyTheme(palette);
        _trimDown.BackColor = Color.Transparent;
        _trimUp.BackColor = Color.Transparent;
        _trimValue.ForeColor = palette.SecondaryText;
        _action.ApplyTheme(palette);
        _sleep.ApplyTheme(palette);
        _action.BackColor = Color.Transparent;
        _sleep.BackColor = Color.Transparent;
        Invalidate(true);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        InvalidateAnimationCache();
        var scale = DeviceDpi / 96f;
        var verticalScale = scale * SystemTextScale.Current;
        var right = (int)(12 * scale);
        if (_compact)
        {
            _sleep.Visible = _receiver?.SupportsPowerControl == true;
            if (_sleep.Visible)
            {
                var checkSize = (int)(22 * scale);
                var sleepSize = (int)(34 * scale);
                _sleep.SetBounds(Width - right - checkSize - (int)(7 * scale) - sleepSize,
                    (int)(5 * verticalScale), sleepSize, (int)(32 * verticalScale));
            }
            _volume.Visible = CompactEngaged;
            _trimDown.Visible = false;
            _trimValue.Visible = false;
            _trimUp.Visible = false;
            if (!CompactEngaged) return;
            var nameLeft = (int)(52 * scale);
            var trailingRight = _sleep.Visible ? _sleep.Left - (int)(6 * scale) : Width - right;
            var showStatus = _streamState is not StreamState.Idle and not StreamState.Streaming;
            var statusWidth = showStatus ? (int)(112 * scale) : 0;
            var sliderLeft = nameLeft + statusWidth;
            _volume.SetBounds(sliderLeft, (int)(34 * verticalScale), Math.Max((int)(80 * scale), trailingRight - sliderLeft), (int)(23 * scale));
            return;
        }
        var showTrim = IsActive;
        _trimDown.Visible = _trimValue.Visible = _trimUp.Visible = showTrim;
        _action.Visible = _dashboardStreamActive;
        _sleep.Visible = _receiver?.SupportsPowerControl == true;
        var actionWidth = (int)(76 * scale);
        var actionRight = Width - right;
        _action.SetBounds(actionRight - actionWidth, (Height - (int)(32 * verticalScale)) / 2, actionWidth, (int)(32 * verticalScale));
        if (_sleep.Visible)
        {
            var sleepRight = _action.Visible ? _action.Left - (int)(8 * scale) : actionRight;
            _sleep.SetBounds(sleepRight - (int)(68 * scale), (Height - (int)(32 * verticalScale)) / 2,
                (int)(68 * scale), (int)(32 * verticalScale));
        }
        var sliderWidth = Math.Max((int)(120 * scale), Math.Min((int)(178 * scale), Width / 3));
        var sliderRight = (_sleep.Visible ? _sleep.Left : _action.Visible ? _action.Left : actionRight) - (int)(10 * scale);
        _volume.SetBounds(sliderRight - sliderWidth, (int)(8 * verticalScale), sliderWidth, (int)(26 * scale));
        if (showTrim) LayoutTrimControls(sliderRight, (int)(39 * verticalScale), scale, verticalScale);
    }

    protected override void OnMouseEnter(EventArgs e) { _hovered = true; _hoverTimer.Start(); PerformLayout(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e)
    {
        if (!ClientRectangle.Contains(PointToClient(Cursor.Position))) { _hovered = false; _hoverTimer.Start(); PerformLayout(); }
        base.OnMouseLeave(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left && (!_volume.Visible || !_volume.Bounds.Contains(e.Location)) &&
            (!_action.Visible || !_action.Bounds.Contains(e.Location)) && (!_sleep.Visible || !_sleep.Bounds.Contains(e.Location))) ActivateRow();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Space or Keys.Enter) { ActivateRow(); e.Handled = true; e.SuppressKeyPress = true; }
        base.OnKeyDown(e);
    }

    protected override void OnEnter(EventArgs e) { base.OnEnter(e); PerformLayout(); Invalidate(); }
    protected override void OnLeave(EventArgs e) { base.OnLeave(e); PerformLayout(); Invalidate(); }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        _equalizerTimer.Enabled = Visible && IsAnimatedState(_streamState);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (_palette.IsHighContrast) { e.Graphics.Clear(SystemColors.Window); return; }
        var bounds = Rectangle.Inflate(ClientRectangle, -1, -1);
        var radius = UiGeometry.Scale(this, 11);
        var highlighted = !_compact ? _selected : IsCompactPlaybackHighlighted(_compactStreamActive, _streamState);
        var baseSurface = highlighted ? _palette.SurfaceSelected : _palette.Surface;
        var hovered = Blend(baseSurface, _palette.SurfaceHover, _hoverAlpha);
        var bgBrush = GetCachedBrush(ref _cachedBackgroundBrush, ref _cachedBackgroundColor, hovered);

        // When repainting a clip rectangle strictly inside the flat card interior
        // (such as the 90 ms equalizer animation), skip the full rounded-path pass.
        if (!e.ClipRectangle.IsEmpty)
        {
            var innerHorizontal = Rectangle.Inflate(bounds, -radius, -2);
            var innerVertical = Rectangle.Inflate(bounds, -2, -radius);
            if (innerHorizontal.Contains(e.ClipRectangle) || innerVertical.Contains(e.ClipRectangle))
            {
                e.Graphics.FillRectangle(bgBrush, e.ClipRectangle);
                return;
            }
        }

        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.Clear(Parent?.BackColor ?? _palette.Surface);
        using var path = UiGeometry.Rounded(bounds, radius);
        using var border = new Pen(highlighted ? _palette.Accent : _palette.Border);
        e.Graphics.FillPath(bgBrush, path);
        e.Graphics.DrawPath(border, path);
    }

    private void AdvanceAnimationFrame()
    {
        _equalizerFrame = (_equalizerFrame + 1) % 6;
        if (!_animationBounds.IsEmpty) Invalidate(_animationBounds);
    }

    private void InvalidateAnimationCache()
    {
        _animationKind = AnimationKind.None;
        _canFastPaintAnimation = false;
    }

    private void AddAnimationBounds(Rectangle area) =>
        _animationBounds = _animationBounds.IsEmpty ? area : Rectangle.Union(_animationBounds, area);

    private void EnsureCachedFonts()
    {
        var scale = SystemTextScale.Current;
        if (_cachedNameFont is not null && Math.Abs(_cachedFontTextScale - scale) < 0.001f && _cachedFontCompact == _compact)
            return;
        DisposeCachedFonts();
        _cachedIconFont = UiGeometry.IconFont(_compact ? 14F : 17F);
        _cachedNameFont = UiGeometry.UiFont(10F, FontStyle.Bold);
        _cachedSecondaryFont = UiGeometry.UiFont(_compact ? 8.5F : 9F);
        _cachedFontTextScale = scale;
        _cachedFontCompact = _compact;
    }

    private void DisposeCachedFonts()
    {
        _cachedIconFont?.Dispose();
        _cachedIconFont = null;
        _cachedNameFont?.Dispose();
        _cachedNameFont = null;
        _cachedSecondaryFont?.Dispose();
        _cachedSecondaryFont = null;
    }

    private static SolidBrush GetCachedBrush(ref SolidBrush? cached, ref Color cachedColor, Color color)
    {
        if (cached is not null && cachedColor == color) return cached;
        cached?.Dispose();
        cached = new SolidBrush(color);
        cachedColor = color;
        return cached;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (_canFastPaintAnimation &&
            _animationKind != AnimationKind.None &&
            !_animationBounds.IsEmpty &&
            !e.ClipRectangle.IsEmpty &&
            _animationBounds.Contains(e.ClipRectangle) &&
            (!Focused || !ShowFocusCues))
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            if (_animationKind == AnimationKind.Equalizer)
                DrawEqualizer(e.Graphics, _equalizerOrigin.X, _equalizerOrigin.Y);
            else if (_animationKind == AnimationKind.PendingSpinner)
                DrawPendingSpinner(e.Graphics, _spinnerBounds);
            return;
        }

        _animationBounds = Rectangle.Empty;
        _animationKind = AnimationKind.None;
        _canFastPaintAnimation = false;
        EnsureCachedFonts();
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        if (_compact)
        {
            PaintCompact(e.Graphics);
            return;
        }
        var s = DeviceDpi / 96f;
        var v = s * SystemTextScale.Current;
        var glyphBox = new Rectangle((int)(14 * s), (Height - (int)(34 * s)) / 2, (int)(34 * s), (int)(34 * s));
        var iconFont = _cachedIconFont!;
        TextRenderer.DrawText(e.Graphics, "\uE767", iconFont, glyphBox, _palette.IsHighContrast ? SystemColors.WindowText : _palette.SecondaryText,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

        var textLeft = glyphBox.Right + (int)(10 * s);
        var nameRight = _volume.Left - (int)(34 * s);
        var nameBounds = new Rectangle(textLeft, (int)(12 * v), Math.Max(40, nameRight - textLeft), (int)(23 * v));
        var statusBounds = new Rectangle(textLeft + (int)(13 * s), nameBounds.Bottom + (int)(2 * v), Math.Max(30, nameRight - textLeft - (int)(13 * s)), (int)(20 * v));
        var nameFont = _cachedNameFont!;
        var secondaryFont = _cachedSecondaryFont!;
        TextRenderer.DrawText(e.Graphics, _receiver?.Name ?? "Speaker", nameFont, nameBounds, _palette.IsHighContrast ? SystemColors.WindowText : _palette.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        var dotSize = UiGeometry.Scale(this, 6);
        var dot = new Rectangle(textLeft, statusBounds.Top + (statusBounds.Height - dotSize) / 2, dotSize, dotSize);
        using var stateBrush = new SolidBrush(_palette.IsHighContrast ? SystemColors.WindowText : _palette.StateColor(_streamState));
        e.Graphics.FillEllipse(stateBrush, dot);
        var detail = string.IsNullOrWhiteSpace(_detail) ? StatusText(_streamState) : $"{StatusText(_streamState)} · {_detail}";
        TextRenderer.DrawText(e.Graphics, detail, secondaryFont, statusBounds, _palette.IsHighContrast ? SystemColors.WindowText : _palette.SecondaryText,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        if (_streamState == StreamState.Streaming)
        {
            var measuredWidth = TextRenderer.MeasureText(_receiver?.Name ?? "", nameFont).Width;
            var naturalX = nameBounds.Left + measuredWidth + (int)(7 * s);
            var eqX = Math.Min(nameRight - (int)(24 * s), naturalX);
            var eqY = nameBounds.Top + (int)(5 * s);
            DrawEqualizer(e.Graphics, eqX, eqY);
            _animationKind = AnimationKind.Equalizer;
            _equalizerOrigin = new Point(eqX, eqY);
            _canFastPaintAnimation = eqX == naturalX && !_animationBounds.IntersectsWith(statusBounds);
        }
        DrawSelection(e.Graphics);
        DrawFocusRing(e.Graphics);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hoverTimer.Dispose();
            _equalizerTimer.Dispose();
            _heightTimer.Dispose();
            _toolTip.Dispose();
            DisposeCachedFonts();
            _cachedBackgroundBrush?.Dispose();
            _cachedBackgroundBrush = null;
            _cachedAccentBrush?.Dispose();
            _cachedAccentBrush = null;
        }
        base.Dispose(disposing);
    }

    private void PaintCompact(Graphics graphics)
    {
        var s = DeviceDpi / 96f;
        var v = s * SystemTextScale.Current;
        var left = (int)(12 * s);
        var glyphSize = (int)(30 * s);
        var glyphTop = CompactExpanded ? (int)(5 * v) : (Height - glyphSize) / 2;
        var glyphBox = new Rectangle(left, glyphTop, glyphSize, glyphSize);
        var nameLeft = glyphBox.Right + (int)(10 * s);
        var checkSize = (int)(22 * s);
        var checkTop = CompactExpanded ? (int)(8 * v) : (Height - checkSize) / 2;
        var checkBox = new Rectangle(Width - (int)(12 * s) - checkSize, checkTop, checkSize, checkSize);
        var nameRight = _sleep.Visible ? _sleep.Left : checkBox.Left;
        var nameBounds = new Rectangle(nameLeft, CompactExpanded ? (int)(5 * v) : 0, Math.Max(40, nameRight - (int)(8 * s) - nameLeft), CompactExpanded ? (int)(25 * v) : Height);

        var iconFont = _cachedIconFont!;
        var nameFont = _cachedNameFont!;
        var statusFont = _cachedSecondaryFont!;
        var tileActive = _streamState == StreamState.Streaming;
        using var tilePath = UiGeometry.Rounded(glyphBox, UiGeometry.Scale(this, 8));
        using var tileBrush = new SolidBrush(tileActive ? _palette.Accent : _palette.SurfaceHover);
        graphics.FillPath(tileBrush, tilePath);
        var iconColor = _palette.IsHighContrast ? SystemColors.WindowText : tileActive ? _palette.OnAccent : _palette.SecondaryText;
        using var centered = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using var iconBrush = new SolidBrush(iconColor);
        graphics.DrawString(DeviceGlyph(), iconFont, iconBrush, glyphBox, centered);
        var nameColor = _palette.IsHighContrast ? SystemColors.WindowText : _palette.Text;
        const TextFormatFlags textFlags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
            TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding |
            TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping;
        TextRenderer.DrawText(graphics, _receiver?.Name ?? "Speaker", nameFont, nameBounds, nameColor, textFlags);

        if (_streamState == StreamState.Streaming)
        {
            var measured = TextRenderer.MeasureText(graphics, _receiver?.Name ?? string.Empty, nameFont, Size.Empty,
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;
            var naturalX = nameLeft + measured + (int)(6 * s);
            var eqX = (int)Math.Min(checkBox.Left - (int)(19 * s), naturalX);
            var eqY = (int)(11 * v);
            DrawEqualizer(graphics, eqX, eqY);
            _animationKind = AnimationKind.Equalizer;
            _equalizerOrigin = new Point(eqX, eqY);
            _canFastPaintAnimation = eqX == naturalX && !_animationBounds.IntersectsWith(checkBox) &&
                                     (!_sleep.Visible || !_animationBounds.IntersectsWith(_sleep.Bounds));
        }

        if (_streamState is not StreamState.Idle and not StreamState.Streaming)
        {
            var dotSize = UiGeometry.Scale(this, 6);
            var dot = new Rectangle(nameLeft, (int)(44 * v) - dotSize / 2, dotSize, dotSize);
            using var stateBrush = new SolidBrush(_palette.IsHighContrast ? SystemColors.WindowText : _palette.StateColor(_streamState));
            graphics.FillEllipse(stateBrush, dot);
            var statusText = _streamState == StreamState.Failed && !string.IsNullOrWhiteSpace(_detail) ? _detail! : StatusText(_streamState);
            var statusRight = CompactEngaged ? _volume.Left : checkBox.Left;
            var statusBounds = new Rectangle(dot.Right + (int)(5 * s), (int)(34 * v), Math.Max(28, statusRight - dot.Right - (int)(8 * s)), (int)(20 * v));
            var statusColor = _palette.IsHighContrast ? SystemColors.WindowText : _palette.SecondaryText;
            TextRenderer.DrawText(graphics, statusText, statusFont, statusBounds, statusColor, textFlags);
        }

        DrawCompactSelection(graphics, checkBox);
        DrawFocusRing(graphics);
    }

    private void DrawPendingSpinner(Graphics graphics, Rectangle bounds)
    {
        using var spinner = new Pen(_palette.Accent, Math.Max(1.5f, 2f * DeviceDpi / 96f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        graphics.DrawArc(spinner, Rectangle.Inflate(bounds, -2, -2), _equalizerFrame * 60, 235);
    }

    private void DrawCompactSelection(Graphics graphics, Rectangle bounds)
    {
        if (IsPendingState(_streamState))
        {
            DrawPendingSpinner(graphics, bounds);
            AddAnimationBounds(Rectangle.Inflate(bounds, 1, 1));
            _animationKind = AnimationKind.PendingSpinner;
            _spinnerBounds = bounds;
            _canFastPaintAnimation = true;
            return;
        }

        var checkWidth = Math.Max(1.5f, 2f * DeviceDpi / 96f);
        if (IsCompactPlaybackHighlighted(_compactStreamActive, _streamState))
        {
            DrawCheckedCircle(graphics, bounds, _palette.IsHighContrast ? SystemColors.Highlight : _palette.Accent,
                _palette.IsHighContrast ? SystemColors.HighlightText : _palette.OnAccent, checkWidth);
            return;
        }

        // Before playback starts, preserve the saved start selection without using
        // the live blue treatment. Once a route is active, only route members are checked.
        if (!_compactStreamActive && _selected)
        {
            DrawCheckedCircle(graphics, bounds, _palette.IsHighContrast ? SystemColors.WindowText : _palette.SecondaryText,
                _palette.IsHighContrast ? SystemColors.Window : _palette.Surface, checkWidth);
            return;
        }

        if (_hoverAlpha >= .25f || Focused)
        {
            using var outline = new Pen(_palette.IsHighContrast ? SystemColors.WindowText : _palette.SecondaryText, Math.Max(1f, 1.5f * DeviceDpi / 96f));
            graphics.DrawEllipse(outline, Rectangle.Inflate(bounds, -1, -1));
        }
    }

    private void ActivateRow()
    {
        Focus();
        if (!_compact || !_compactStreamActive)
        {
            ToggleSelection();
            return;
        }

        if (_receiver is null) return;
        if (_streamState == StreamState.Failed || !IsActive)
        {
            _selected = true;
            SetPlaybackState(StreamState.Connecting, "Connecting…");
            ConnectRequested?.Invoke(this, new(_receiver.Id));
        }
        else
        {
            _selected = false;
            SetPlaybackState(StreamState.Idle);
            DisconnectRequested?.Invoke(this, new(_receiver.Id));
        }
    }

    private void ToggleSelection()
    {
        _selected = !_selected;
        UpdateVolumePresentation();
        UpdateAccessibility();
        UpdateCompactHeight(Visible && IsHandleCreated);
        Invalidate();
        if (_receiver is not null) SelectionChanged?.Invoke(this, new(_receiver.Id, _selected));
    }

    private void UpdateAccessibility()
    {
        var name = _receiver?.Name ?? "Speaker";
        var state = StatusText(_streamState);
        if (_compact)
        {
            AccessibleRole = _compactStreamActive ? AccessibleRole.PushButton : AccessibleRole.CheckButton;
            var action = !_compactStreamActive
                ? _selected ? "unselect" : "select"
                : _streamState == StreamState.Failed ? "retry"
                : IsActive ? "disconnect" : "connect";
            AccessibleName = $"{name}, {action}";
            AccessibleDescription = $"{state}, volume {_volume.Value} percent, alignment trim {_alignmentTrimMilliseconds} milliseconds. Press Space or Enter to {action}.";
        }
        else
        {
            AccessibleRole = AccessibleRole.CheckButton;
            AccessibleName = $"{name} AirPlay speaker";
            AccessibleDescription = $"{name}, {state}, volume {_volume.Value} percent, alignment trim {_alignmentTrimMilliseconds} milliseconds. Press Space or Enter to toggle selection.";
        }
    }

    private void CommitVolume()
    {
        UpdateAccessibility();
        if (_receiver is not null) VolumeCommitted?.Invoke(this, new(_receiver.Id, _volume.Value));
    }

    private void AdjustAlignmentTrim(int delta)
    {
        var before = _alignmentTrimMilliseconds;
        SetAlignmentTrim(before + delta);
        if (_alignmentTrimMilliseconds != before && _receiver is not null)
            AlignmentTrimChanged?.Invoke(this, new(_receiver.Id, _alignmentTrimMilliseconds));
    }

    public void SetAlignmentTrim(int milliseconds)
    {
        var clamped = Math.Clamp(milliseconds, ReceiverAlignmentPlan.MinimumTrimMilliseconds, ReceiverAlignmentPlan.MaximumTrimMilliseconds);
        if (_alignmentTrimInitialized && clamped == _alignmentTrimMilliseconds) return;
        _alignmentTrimInitialized = true;
        _alignmentTrimMilliseconds = clamped;
        _trimValue.Text = $"Sync {_alignmentTrimMilliseconds} ms";
        _trimValue.AccessibleDescription = $"Additional alignment delay is {_alignmentTrimMilliseconds} milliseconds.";
        _trimDown.Enabled = _alignmentTrimMilliseconds > 0;
        _trimUp.Enabled = _alignmentTrimMilliseconds < ReceiverAlignmentPlan.MaximumTrimMilliseconds;
        UpdateAccessibility();
    }

    private void LayoutTrimControls(int right, int top, float scale, float verticalScale)
    {
        var buttonWidth = (int)(26 * scale);
        var valueWidth = (int)(68 * scale);
        var height = (int)(24 * verticalScale);
        var total = buttonWidth * 2 + valueWidth;
        var left = right - total;
        _trimDown.SetBounds(left, top, buttonWidth, height);
        _trimValue.SetBounds(_trimDown.Right, top, valueWidth, height);
        _trimUp.SetBounds(_trimValue.Right, top, buttonWidth, height);
    }

    private void AnimateHover()
    {
        var target = _hovered ? 1f : 0f;
        _hoverAlpha += Math.Sign(target - _hoverAlpha) * 0.16f;
        if (Math.Abs(target - _hoverAlpha) <= 0.17f) { _hoverAlpha = target; _hoverTimer.Stop(); }
        Invalidate();
    }

    private bool CompactEngaged => _compact && (_compactStreamActive ? IsActive : _selected);
    private bool CompactExpanded => CompactEngaged || (_compact && _streamState is not StreamState.Idle and not StreamState.Streaming);

    internal static bool IsCompactPlaybackHighlighted(bool streamActive, StreamState state) =>
        streamActive && state is not StreamState.Idle and not StreamState.Failed;

    private void UpdateVolumePresentation()
    {
        var liveHighlight = IsCompactPlaybackHighlighted(_compactStreamActive, _streamState);
        _volume.AccentFill = _compact ? liveHighlight : _selected || _streamState == StreamState.Streaming;
        _volume.Dimmed = _compact ? !liveHighlight : !_selected && !IsActive;
        _volume.Invalidate();
    }

    private void UpdateCompactHeight(bool animate)
    {
        if (!_compact) return;
        var target = UiGeometry.ScaleText(this, CompactExpanded ? 64 : 44);
        if (Height == target) return;
        if (!animate)
        {
            _heightTimer.Stop();
            Height = target;
            PerformLayout();
            return;
        }
        _heightStart = Height;
        _heightTarget = target;
        _heightFrame = 0;
        _heightTimer.Start();
    }

    private void AnimateHeight()
    {
        _heightFrame++;
        var progress = Math.Min(1f, _heightFrame / 10f);
        var eased = 1f - MathF.Pow(1f - progress, 3f);
        Height = (int)Math.Round(_heightStart + (_heightTarget - _heightStart) * eased);
        PerformLayout();
        if (progress >= 1f) _heightTimer.Stop();
    }

    private void DrawSelection(Graphics graphics)
    {
        var size = UiGeometry.Scale(this, 18);
        var box = new Rectangle(_volume.Left - UiGeometry.Scale(this, 27), _volume.Top + (_volume.Height - size) / 2, size, size);
        if (_selected)
        {
            DrawCheckedCircle(graphics, box, _palette.IsHighContrast ? SystemColors.Highlight : _palette.Accent,
                _palette.IsHighContrast ? SystemColors.HighlightText : _palette.OnAccent, UiGeometry.Scale(this, 2));
            return;
        }
        using var pen = new Pen(_palette.IsHighContrast ? SystemColors.WindowText : _palette.SecondaryText, Math.Max(1f, 1.5f * DeviceDpi / 96f));
        graphics.DrawEllipse(pen, box);
    }

    private static void DrawCheckedCircle(Graphics graphics, Rectangle bounds, Color fill, Color check, float checkWidth)
    {
        using var brush = new SolidBrush(fill);
        graphics.FillEllipse(brush, bounds);
        using var pen = new Pen(check, checkWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        graphics.DrawLines(pen,
        [
            new(bounds.Left + bounds.Width / 4, bounds.Top + bounds.Height / 2),
            new(bounds.Left + bounds.Width * 5 / 12, bounds.Bottom - bounds.Height / 4),
            new(bounds.Right - bounds.Width / 5, bounds.Top + bounds.Height / 3)
        ]);
    }

    private void DrawFocusRing(Graphics graphics)
    {
        if (!Focused || !ShowFocusCues) return;
        var focus = Rectangle.Inflate(ClientRectangle, -3, -3);
        using var pen = new Pen(_palette.IsHighContrast ? SystemColors.Highlight : _palette.Focus, UiGeometry.Scale(this, 2));
        using var focusPath = UiGeometry.Rounded(focus, UiGeometry.Scale(this, 9));
        graphics.DrawPath(pen, focusPath);
    }

    private void UpdateDashboardPresentation()
    {
        if (_compact) return;
        _action.Visible = _dashboardStreamActive;
        _action.Text = IsActive ? "Leave" : "Join";
        _action.Quiet = IsActive;
        _action.AccessibleName = $"{_action.Text} {_receiver?.Name ?? "speaker"}";
        _volume.Dimmed = !_selected && !IsActive;
        UpdateAccessibility();
        PerformLayout();
        Invalidate(true);
    }

    private void DrawEqualizer(Graphics graphics, int x, int y)
    {
        var unit = UiGeometry.Scale(this, 2);
        var phase = _equalizerFrame % 3;
        var h0 = 2 + phase;
        var h1 = 4 - phase;
        var h2 = 2 + ((_equalizerFrame + 1) % 3);
        var brush = GetCachedBrush(ref _cachedAccentBrush, ref _cachedAccentColor, _palette.Accent);
        graphics.FillRectangle(brush, x, y + unit * (4 - h0), unit, unit * h0);
        graphics.FillRectangle(brush, x + unit * 2, y + unit * (4 - h1), unit, unit * h1);
        graphics.FillRectangle(brush, x + unit * 4, y + unit * (4 - h2), unit, unit * h2);
        AddAnimationBounds(new Rectangle(x - 1, y - 1, unit * 5 + 2, unit * 4 + 2));
    }

    private static string StatusText(StreamState state) => state switch
    {
        StreamState.Idle => "Available",
        StreamState.Streaming => "Streaming",
        StreamState.Standby => "Standby — waiting for audio",
        StreamState.Failed => "Connection failed",
        StreamState.Reconnecting => "Reconnecting…",
        _ => state.ToString()
    };

    private static bool IsPendingState(StreamState state) => state is
        StreamState.Discovering or StreamState.Connecting or StreamState.Negotiating or
        StreamState.Buffering or StreamState.Reconnecting;

    private static bool IsAnimatedState(StreamState state) => state == StreamState.Streaming || IsPendingState(state);

    private string DeviceGlyph()
    {
        if (_receiver?.DeviceType.Equals("apple-tv", StringComparison.OrdinalIgnoreCase) == true) return "\uE7F4";
        if (_receiver?.DeviceType.Equals("computer", StringComparison.OrdinalIgnoreCase) == true) return "\uE770";
        if (_receiver?.DeviceType.Equals("homepod", StringComparison.OrdinalIgnoreCase) == true) return "\uE767";
        var identity = $"{_receiver?.Name} {_receiver?.Address}";
        if (identity.Contains("laptop", StringComparison.OrdinalIgnoreCase) ||
            identity.Contains("computer", StringComparison.OrdinalIgnoreCase) ||
            identity.Contains("windows", StringComparison.OrdinalIgnoreCase) ||
            identity.Contains("mac", StringComparison.OrdinalIgnoreCase) ||
            identity.Contains(" pc", StringComparison.OrdinalIgnoreCase)) return "\uE770";
        if (identity.Contains("tv", StringComparison.OrdinalIgnoreCase) ||
            identity.Contains("media", StringComparison.OrdinalIgnoreCase) ||
            identity.Contains("roku", StringComparison.OrdinalIgnoreCase)) return "\uE7F4";
        return "\uE767";
    }

    private static Color Blend(Color a, Color b, float amount) => Color.FromArgb(
        (int)(a.A + (b.A - a.A) * amount), (int)(a.R + (b.R - a.R) * amount),
        (int)(a.G + (b.G - a.G) * amount), (int)(a.B + (b.B - a.B) * amount));
}
