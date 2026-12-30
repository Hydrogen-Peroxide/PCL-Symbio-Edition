using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using PCL.Core.App.Localization;

namespace PCL;

public sealed partial class WidgetBoard
{
    private static string RecentName(HomePlayHistory history) =>
        string.IsNullOrEmpty(history.Instance) ? Lang.Text("Widgets.Empty") :
        history.Bedrock ? history.Instance : System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(history.Instance));

    private FrameworkElement Greeting(bool live)
    {
        var avatar = new Ellipse { Width = live ? 40 : 25, Height = live ? 40 : 25,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, live ? 10 : 5, 0) };
        var hello = Label("", live ? 15 : 10);
        hello.FontWeight = FontWeights.SemiBold;
        var date = Label("", live ? 12 : 9);
        date.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { hello, date } };
        var panel = new DockPanel { Children = { avatar, text } };
        void Update()
        {
            var now = DateTime.Now;
            var key = now.Hour switch { < 6 => "Night", < 12 => "Morning", < 18 => "Afternoon", _ => "Evening" };
            var salutation = Lang.Text("Widgets." + key);
            hello.Text = string.IsNullOrWhiteSpace(state.AccountName) ? salutation :
                Lang.Text("Widgets.Hello", salutation, state.AccountName);
            date.Text = Lang.Date(now, "M") + "  " + Lang.Date(now, "ddd");
            avatar.Visibility = state.AccountAvatar == null ? Visibility.Collapsed : Visibility.Visible;
            if (state.AccountAvatar != null && (avatar.Fill as ImageBrush)?.ImageSource != state.AccountAvatar)
                avatar.Fill = new ImageBrush(state.AccountAvatar) { Stretch = Stretch.UniformToFill };
        }
        Update();
        if (live) refresh.Add(Update);
        return panel;
    }

    private FrameworkElement AnalogClock(bool live)
    {
        var face = new Canvas { Width = 120, Height = 120 };
        var rim = new Ellipse { Width = 120, Height = 120, StrokeThickness = 1 };
        rim.SetResourceReference(Shape.FillProperty, "SyCardFill");
        rim.SetResourceReference(Shape.StrokeProperty, "SySurfaceStroke");
        face.Children.Add(rim);
        RotateTransform Stroke(double from, double to, double width, string brush, double angle = 0)
        {
            var transform = new RotateTransform(angle, 60, 60);
            var line = new Line { X1 = 60, X2 = 60, Y1 = 60 - from, Y2 = 60 - to, StrokeThickness = width,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, RenderTransform = transform };
            line.SetResourceReference(Shape.StrokeProperty, brush);
            face.Children.Add(line);
            return transform;
        }
        for (var i = 0; i < 60; i++)
        {
            var hour = i % 5 == 0;
            Stroke(hour ? 48 : 53, 55, hour ? 2 : .7, hour ? "SyText" : "SyTextSecondary", i * 6);
        }
        var hours = Stroke(-3, 28, 5, "SyText");
        var minutes = Stroke(-3, 42, 3, "SyText");
        var seconds = Stroke(-8, 45, 1.5, "SyAccentText");
        void Update()
        {
            var now = DateTime.Now;
            hours.Angle = now.Hour * 30 + now.Minute * .5;
            minutes.Angle = now.Minute * 6 + now.Second * .1;
            seconds.Angle = now.Second * 6;
            face.ToolTip = Lang.Date(now, "T");
        }
        Update();
        if (live) refresh.Add(Update);
        return new Viewbox { Child = face };
    }

    private sealed class CalendarGrid : Panel
    {
        private const int Weeks = 14;
        private const int Days = 7;
        internal const int CellCount = Weeks * Days;

        protected override Size MeasureOverride(Size availableSize)
        {
            foreach (UIElement child in InternalChildren) child.Measure(availableSize);
            return new Size(Math.Min(availableSize.Width, Weeks * 18), Math.Min(availableSize.Height, Days * 18));
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            // 先在物理像素中确定统一步长，避免逐格取整和二次缩放交替放大缝隙。
            var dpi = VisualTreeHelper.GetDpi(this);
            var width = Math.Round(finalSize.Width * dpi.DpiScaleX);
            var height = Math.Round(finalSize.Height * dpi.DpiScaleY);
            var pitch = Math.Floor(Math.Min(width / Weeks, height / Days));
            var gap = Math.Min(Math.Round(3 * dpi.DpiScaleX), Math.Round(pitch / 6));
            var side = Math.Floor(Math.Min((width - (Weeks - 1) * gap) / Weeks,
                (height - (Days - 1) * gap) / Days));
            var step = side + gap;
            var left = Math.Floor((width - Weeks * step + gap) / 2);
            var top = Math.Floor((height - Days * step + gap) / 2);
            var radius = new CornerRadius(Math.Min(4, side / dpi.DpiScaleX * .2));
            for (var i = 0; i < InternalChildren.Count; i++)
            {
                var cell = (Border)InternalChildren[i];
                cell.CornerRadius = ((Border)cell.Child).CornerRadius = radius;
                cell.Arrange(new Rect((left + i / Days * step) / dpi.DpiScaleX,
                    (top + i % Days * step) / dpi.DpiScaleY, side / dpi.DpiScaleX, side / dpi.DpiScaleY));
            }
            return finalSize;
        }
    }

    private FrameworkElement Calendar(HomePlayHistory history, bool live)
    {
        var grid = new CalendarGrid();
        var cells = new List<(Border Cell, Border Fill)>();
        for (var i = 0; i < CalendarGrid.CellCount; i++)
        {
            var fill = new Border();
            fill.SetResourceReference(Border.BackgroundProperty, "SyAccentFill");
            var cell = new Border { Child = fill };
            cell.SetResourceReference(Border.BackgroundProperty, "SyButtonPressed");
            grid.Children.Add(cell);
            cells.Add((cell, fill));
        }
        void Paint(HomePlayHistory record)
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            var start = today.AddDays(-91 - ((int)today.DayOfWeek + 6) % 7);
            for (var i = 0; i < cells.Count; i++)
            {
                var date = start.AddDays(i);
                var (cell, fill) = cells[i];
                cell.Visibility = date > today ? Visibility.Hidden : Visibility.Visible;
                cell.BorderThickness = new Thickness(date == today ? 1 : 0);
                cell.SetResourceReference(Border.BorderBrushProperty, "SyTextSecondary");
                var seconds = record.PlayedOn(date);
                fill.Opacity = seconds switch { 0 => 0, < 900 => .3, < 3600 => .55, < 7200 => .8, _ => 1 };
                cell.ToolTip = Lang.Date(date.ToDateTime(TimeOnly.MinValue), "d") + "  " + Lang.Text("Widgets.Minutes", seconds / 60);
            }
        }
        Paint(history);
        if (live)
        {
            var last = DateTime.MinValue;
            refresh.Add(() =>
            {
                if ((DateTime.Now - last).TotalSeconds < 30 && DateTime.Today == last.Date) return;
                last = DateTime.Now;
                Paint(HomePlayHistory.Read());
            });
        }
        return grid;
    }
}
