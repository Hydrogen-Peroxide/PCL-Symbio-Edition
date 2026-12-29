using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PCL.Core.App.Localization;
using Path = System.Windows.Shapes.Path;

namespace PCL;

internal sealed class DownloadTaskRows : Grid
{
    private string? _failure;

    internal DownloadTaskRows()
    {
        Margin = new Thickness(14, 40, 15, 10);
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 72 });
        ColumnDefinitions.Add(new ColumnDefinition());
    }

    internal void Refresh(IReadOnlyList<ModLoader.LoaderBase> tasks)
    {
        if (_failure != null || RowDefinitions.Count != tasks.Count)
        {
            _failure = null;
            Children.Clear();
            RowDefinitions.Clear();
            for (var row = 0; row < tasks.Count; row++)
            {
                RowDefinitions.Add(new RowDefinition { Height = new GridLength(26) });
                Children.Add(CreateStatus(tasks[row].State, row));
                var title = new TextBlock();
                SetColumn(title, 1);
                SetRow(title, row);
                Children.Add(title);
            }
        }

        for (var row = 0; row < tasks.Count; row++)
        {
            var task = tasks[row];
            var state = task.State;
            var warning = state == ModBase.LoadState.Finished ? task.CompletionWarning : null;
            var index = row * 2;
            var status = (FrameworkElement)Children[index];
            if (!Equals(status.Tag, (state, warning)))
            {
                status = CreateStatus(state, row, warning);
                Children.RemoveAt(index);
                Children.Insert(index, status);
            }

            if (state == ModBase.LoadState.Loading && status is TextBlock progress)
                progress.Text = task.ShowProgressPercentage ? Lang.Number(task.Progress, "P2") : Lang.Text("Speed.Progress.Working");
            ((TextBlock)Children[index + 1]).Text = task.name;
        }
    }

    private static FrameworkElement CreateStatus(ModBase.LoadState state, int row, string? warning = null)
    {
        FrameworkElement status;
        if (state == ModBase.LoadState.Loading || warning is not null)
        {
            var progress = new TextBlock { Text = warning is null ? "" : "!", ToolTip = warning };
            progress.SetResourceReference(TextBlock.ForegroundProperty, "ColorBrush3");
            status = progress;
        }
        else
        {
            var (geometry, width, height, top) = state switch
            {
                ModBase.LoadState.Waiting => ("M5,0 a5,5 360 1 0 0,0.0001 m15,0 a5,5 360 1 0 0,0.0001 m15,0 a5,5 360 1 0 0,0.0001 Z", 18, 6, 7),
                ModBase.LoadState.Finished => ("M23.75,33.25 L34.83,44.33 52.25,22.17 57,26.92 34.83,53.83 19,38 Z", 15, 16, 3),
                _ => ("M2.5,0 L0,2.5 7.5,10 0,17.5 2.5,20 10,12.5 17.5,20 20,17.5 12.5,10 20,2.5 17.5,0 10,7.5 Z", 15, 15, 1)
            };
            var icon = new Path
            {
                Data = Geometry.Parse(geometry), Stretch = Stretch.Uniform, Width = width, Height = height,
                Margin = new Thickness(0, top, 0, 0), VerticalAlignment = VerticalAlignment.Top
            };
            icon.SetResourceReference(Path.FillProperty, "ColorBrush3");
            status = icon;
        }
        status.Tag = (state, warning);
        status.HorizontalAlignment = HorizontalAlignment.Center;
        SetRow(status, row);
        return status;
    }

    internal void ShowFailure(string message)
    {
        if (message == _failure) return;
        _failure = message;
        Children.Clear();
        RowDefinitions.Clear();
        Children.Add(CreateStatus(ModBase.LoadState.Failed, 0));
        var detail = new TextBlock
        {
            Text = message, TextWrapping = TextWrapping.Wrap,
            ToolTip = Lang.Text("Speed.Error.ClickToCopy"), Margin = new Thickness(0, 0, 0, 5)
        };
        detail.MouseLeftButtonDown += (_, _) =>
        {
            ModBase.ClipboardSet(message, false);
            HintService.Hint(Lang.Text("Speed.Error.Copied"), HintType.Success);
        };
        SetColumn(detail, 1);
        Children.Add(detail);
    }
}
