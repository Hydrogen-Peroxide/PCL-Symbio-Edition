using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using PCL.Core.App.Localization;

namespace PCL.Core.UI.Controls;

public partial class MicrosoftVerification : UserControl
{
    private CancellationTokenSource? active;
    private readonly DispatcherTimer autoOpen = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private bool pendingOpen;
    private string address = "";

    public MicrosoftVerification()
    {
        InitializeComponent();
        autoOpen.Tick += (_, _) => OpenPage();
    }

    public async Task<T> RunAsync<T>(bool bedrock, CancellationTokenSource cancellation,
        Func<Action<string, string>, CancellationToken, Task<T>> login)
    {
        var token = cancellation.Token;
        IInputElement? previous = null;
        Dispatcher.Invoke(() =>
        {
            token.ThrowIfCancellationRequested();
            if (active != null) throw new InvalidOperationException(Lang.Text("Symbio.Account.Wait"));
            active = cancellation;
        });
        try
        {
            var result = await login((code, url) => Dispatcher.Invoke(() =>
            {
                token.ThrowIfCancellationRequested();
                if (active != cancellation) return;
                ArgumentException.ThrowIfNullOrWhiteSpace(code);
                if (Visibility != Visibility.Visible)
                {
                    previous = Keyboard.FocusedElement;
                    if (TryFindResource("SyFlyoutFill") != null)
                    {
                        Card.SetResourceReference(Border.BackgroundProperty, "SyFlyoutFill");
                        SetResourceReference(ForegroundProperty, "SyText");
                    }
                    Heading.Text = Lang.Text(bedrock ? "Verification.Bedrock" : "Verification.Java");
                }
                ShowCode(code, url);
                Visibility = Visibility.Visible;
                AnimateEntrance(Card);
                CancelButton.Focus();
            }), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            if (!Dispatcher.HasShutdownStarted)
                await Dispatcher.Invoke<Task>(() => CloseAsync(previous)).ConfigureAwait(false);
        }
    }

    private async Task CloseAsync(IInputElement? previous)
    {
        StopAutoOpen();
        Card.IsHitTestVisible = false;
        try
        {
            if (!IsVisible || !SystemParameters.ClientAreaAnimation) return;
            var duration = new Duration(TimeSpan.FromMilliseconds(180));
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var fade = new DoubleAnimation(Opacity, 0, duration) { EasingFunction = ease };
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fade.Completed += (_, _) => done.TrySetResult();
            if (Card.RenderTransform is TranslateTransform offset)
                offset.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(offset.Y, 14, duration) { EasingFunction = ease });
            BeginAnimation(OpacityProperty, fade);
            // 窗口隐藏时 WPF 可能暂停动画，不能让登录一直等着退场。
            await Task.WhenAny(done.Task, Task.Delay(350));
        }
        finally
        {
            Visibility = Details.Visibility = Visibility.Collapsed;
            BeginAnimation(OpacityProperty, null);
            Card.BeginAnimation(OpacityProperty, null);
            Card.ClearValue(RenderTransformProperty);
            Card.IsHitTestVisible = true;
            address = Code.Text = CopyStatus.Text = Link.Text = "";
            active = null;
            if (previous is UIElement { IsVisible: true } element) element.Focus();
        }
    }

    private static void AnimateEntrance(FrameworkElement element)
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        var offset = new TranslateTransform();
        element.RenderTransform = offset;
        var duration = new Duration(TimeSpan.FromMilliseconds(240));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        offset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(16, 0, duration)
            { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration)
            { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
    }

    private void ShowCode(string code, string url)
    {
        StopAutoOpen();
        address = Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri.AbsoluteUri : "https://www.microsoft.com/link";
        Instructions.Text = Lang.Text("Verification.Instructions");
        Code.Text = code;
        Link.Text = Lang.Text("Verification.Link", address);
        Details.Visibility = Visibility.Visible;
        pendingOpen = true;
        var request = active;
        // 先让启动器绘制验证码，再将焦点交给浏览器。
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (request == null || active != request || request.IsCancellationRequested || !pendingOpen) return;
            CopyCode();
            if (pendingOpen) autoOpen.Start();
        }));
    }

    private void CopyCode()
    {
        try
        {
            Clipboard.SetText(Code.Text);
            CopyStatus.Text = Lang.Text("Verification.Copied");
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            CopyStatus.Text = Lang.Text("Common.Hint.CopyFailed");
        }
    }

    private void StopAutoOpen()
    {
        pendingOpen = false;
        autoOpen.Stop();
    }

    private void OpenPage()
    {
        StopAutoOpen();
        if (!Card.IsHitTestVisible || active is not { IsCancellationRequested: false } || Code.Text.Length == 0) return;
        try
        {
            Process.Start(new ProcessStartInfo(address) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Instructions.Text = Lang.Text("Verification.Manual");
        }
    }

    private void CopyClick(object sender, RoutedEventArgs e) => CopyCode();
    private void OpenClick(object sender, RoutedEventArgs e) => OpenPage();
    private void CancelClick(object sender, RoutedEventArgs e)
    {
        if (Card.IsHitTestVisible) active?.Cancel();
    }
    private void OnUnloaded(object sender, RoutedEventArgs e) => active?.Cancel();

    private void HandleKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (Card.IsHitTestVisible) active?.Cancel();
    }
}
