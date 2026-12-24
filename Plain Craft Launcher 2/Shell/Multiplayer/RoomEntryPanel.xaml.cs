using System.Windows;
using System.Windows.Input;

namespace PCL;

public partial class RoomEntryPanel
{
    public RoomEntryPanel()
    {
        InitializeComponent();
        BtnJoin.Click += (_, e) => Join?.Invoke(this, e);
        BtnHost.Click += (_, e) => Host?.Invoke(this, e);
    }

    public event RoutedEventHandler? Join;
    public event RoutedEventHandler? Host;

    private void Room_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !BtnJoin.IsEnabled) return;
        e.Handled = true;
        Join?.Invoke(this, e);
    }
}
