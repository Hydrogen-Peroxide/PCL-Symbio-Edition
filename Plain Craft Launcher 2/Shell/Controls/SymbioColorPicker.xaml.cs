using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace PCL;

public partial class SymbioColorPicker
{
    private readonly SolidColorBrush _planeHue = new(Colors.Red);
    private Color _color = Colors.Black;
    private double _hue;
    private double _saturation;
    private double _value;
    private bool _updatingRgb;
    private Grid? _pendingTrack;
    private Point _pendingPosition;

    public SymbioColorPicker()
    {
        InitializeComponent();
        PlaneBase.Background = _planeHue;
        SynchronizeRgbFields();
    }

    public Color SelectedColor
    {
        get => _color;
        set
        {
            if (_color == value) return;
            SetRgbColor(value);
            SynchronizeRgbFields();
        }
    }

    public event EventHandler? ColorPicked;

    internal void FocusColorPlane() => ColorPlane.Focus();

    internal void ResetInteraction()
    {
        CancelPendingMove();
        if (ColorPlane.IsMouseCaptured) ColorPlane.ReleaseMouseCapture();
        if (HueTrack.IsMouseCaptured) HueTrack.ReleaseMouseCapture();
        SynchronizeRgbFields();
    }

    private void SetRgbColor(Color color)
    {
        if (_color == color) return;
        _color = color;

        var maximum = Math.Max(color.R, Math.Max(color.G, color.B));
        var minimum = Math.Min(color.R, Math.Min(color.G, color.B));
        var chroma = maximum - minimum;
        _value = maximum / 255d;
        _saturation = maximum == 0 ? 0 : (double)chroma / maximum;

        // 无彩色无法反推色相，保留上次选择，便于继续调整饱和度和明度。
        if (chroma > 0)
        {
            double sector;
            if (maximum == color.R) sector = (double)(color.G - color.B) / chroma;
            else if (maximum == color.G) sector = 2 + (double)(color.B - color.R) / chroma;
            else sector = 4 + (double)(color.R - color.G) / chroma;
            _hue = (sector * 60 + 360) % 360;
        }
        UpdateTracks();
    }

    private static Color FromHsv(double hue, double saturation, double value)
    {
        var sector = hue % 360 / 60;
        var chroma = value * saturation;
        var second = chroma * (1 - Math.Abs(sector % 2 - 1));
        var (red, green, blue) = (int)sector switch
        {
            0 => (chroma, second, 0d),
            1 => (second, chroma, 0d),
            2 => (0d, chroma, second),
            3 => (0d, second, chroma),
            4 => (second, 0d, chroma),
            _ => (chroma, 0d, second)
        };
        var offset = value - chroma;
        return Color.FromRgb(ToByte(red + offset), ToByte(green + offset), ToByte(blue + offset));
    }

    private static byte ToByte(double channel) => (byte)Math.Round(Math.Clamp(channel, 0, 1) * 255);

    private void UpdateTracks()
    {
        var hueColor = FromHsv(_hue, 1, 1);
        if (_planeHue.Color != hueColor) _planeHue.Color = hueColor;
        PlaneMarker.X = _saturation * ColorPlane.ActualWidth;
        PlaneMarker.Y = (1 - _value) * ColorPlane.ActualHeight;
        HueMarker.X = _hue / 360 * HueTrack.ActualWidth;
    }

    private void Track_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTracks();

    private void Track_MouseDown(object sender, MouseButtonEventArgs e)
    {
        var track = (Grid)sender;
        track.Focus();
        track.CaptureMouse();
        SelectPosition(track, e.GetPosition(track), confirm: true);
        e.Handled = true;
    }

    private void Track_MouseMove(object sender, MouseEventArgs e)
    {
        var track = (Grid)sender;
        if (!track.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;
        // 一帧内只用最后的指针位置，避免反复校验和排版四个文本框。
        _pendingPosition = e.GetPosition(track);
        if (_pendingTrack is null) CompositionTarget.Rendering += ApplyPendingMove;
        _pendingTrack = track;
    }

    private void ApplyPendingMove(object? sender, EventArgs e)
    {
        var track = _pendingTrack;
        CancelPendingMove();
        if (track is { IsMouseCaptured: true }) SelectPosition(track, _pendingPosition, confirm: false);
    }

    private void CancelPendingMove()
    {
        if (_pendingTrack is null) return;
        CompositionTarget.Rendering -= ApplyPendingMove;
        _pendingTrack = null;
    }

    private void Track_LostCapture(object sender, MouseEventArgs e) => CancelPendingMove();

    private void Track_MouseUp(object sender, MouseButtonEventArgs e)
    {
        var track = (Grid)sender;
        if (!track.IsMouseCaptured) return;
        CancelPendingMove();
        SelectPosition(track, e.GetPosition(track), confirm: false);
        track.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void SelectPosition(Grid track, Point point, bool confirm)
    {
        if (track.ActualWidth <= 0 || track.ActualHeight <= 0) return;

        var fraction = Math.Clamp(point.X / track.ActualWidth, 0, 1);
        if (track == HueTrack)
            _hue = fraction * 360;
        else
        {
            _saturation = fraction;
            _value = 1 - Math.Clamp(point.Y / track.ActualHeight, 0, 1);
        }
        PickCurrentColor(confirm);
    }

    private void Track_KeyDown(object sender, KeyEventArgs e)
    {
        var direction = e.Key switch
        {
            Key.Left or Key.Down => -1,
            Key.Right or Key.Up => 1,
            _ => 0
        };
        if (direction == 0) return;

        var fine = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        if (sender == HueTrack)
            _hue = Math.Clamp(_hue + direction * (fine ? 1 : 5), 0, 360);
        else if (e.Key is Key.Left or Key.Right)
            _saturation = Math.Clamp(_saturation + direction * (fine ? .01 : .05), 0, 1);
        else
            _value = Math.Clamp(_value + direction * (fine ? .01 : .05), 0, 1);

        PickCurrentColor(confirm: true);
        e.Handled = true;
    }

    private void PickCurrentColor(bool confirm)
    {
        UpdateTracks();
        var color = FromHsv(_hue, _saturation, _value);
        if (color == _color && !confirm) return;

        _color = color;
        SynchronizeRgbFields();
        ColorPicked?.Invoke(this, EventArgs.Empty);
    }

    private void SynchronizeRgbFields()
    {
        _updatingRgb = true;
        try
        {
            Red.Text = _color.R.ToString(CultureInfo.InvariantCulture);
            Green.Text = _color.G.ToString(CultureInfo.InvariantCulture);
            Blue.Text = _color.B.ToString(CultureInfo.InvariantCulture);
            RgbError.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _updatingRgb = false;
        }
    }

    private void Rgb_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingRgb || RgbError is null) return;
        if (!TryReadChannel(Red, out var red) || !TryReadChannel(Green, out var green) ||
            !TryReadChannel(Blue, out var blue))
        {
            RgbError.Visibility = Visibility.Visible;
            return;
        }

        RgbError.Visibility = Visibility.Collapsed;
        SetRgbColor(Color.FromRgb(red, green, blue));
        ColorPicked?.Invoke(this, EventArgs.Empty);
    }

    private void Rgb_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!TryReadChannel((TextBox)sender, out _))
            SynchronizeRgbFields();
    }

    private static bool TryReadChannel(TextBox input, out byte channel) =>
        byte.TryParse(input.Text, NumberStyles.None, CultureInfo.InvariantCulture, out channel);
}
