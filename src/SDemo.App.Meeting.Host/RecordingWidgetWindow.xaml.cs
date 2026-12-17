using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using SDemo.App.Meeting.Contracts;
using SDemo.App.Meeting.Core;

namespace SDemo.App.Meeting.Host;

/// <summary>
/// 录音小组件（mockup 06）：录音/转写时出现的半透明置顶小窗，不抢焦点，结束后自动消失。
/// 数据只读 <see cref="IRecorderController.Snapshot"/>，结束/取消仍走同一条录音状态机。
/// </summary>
public partial class RecordingWidgetWindow : Window, IDisposable
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private readonly IRecorderController _recorder;
    private readonly Action _showMain;
    private bool _stopPending;
    private bool _disposed;

    public RecordingWidgetWindow(IRecorderController recorder, Action showMain)
    {
        _recorder = recorder;
        _showMain = showMain;
        InitializeComponent();

        SourceInitialized += OnSourceInitialized;
        Closed += (_, _) => Unsubscribe();
        _recorder.Changed += OnRecorderChanged;

        Apply(_recorder.Snapshot);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        // 不抢焦点、不进 Alt+Tab：悬浮小窗只负责显示与按钮点击
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;

        var style = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
        style |= WsExToolWindow | WsExNoActivate;
        SetWindowLongPtr(handle, GwlExStyle, new IntPtr(style));
    }

    private void OnRecorderChanged(RecordingSnapshot snapshot)
    {
        if (_disposed) return;
        _ = Dispatcher.BeginInvoke(() => Apply(snapshot));
    }

    private void Apply(RecordingSnapshot snapshot)
    {
        var show = snapshot.Phase == RecordingPhase.Recording;
        if (!show)
        {
            if (IsVisible) Hide();
            _stopPending = false;
            UpdateButtons();
            return;
        }

        PhaseText.Text = "录音中 · 麦克风";
        RateText.Text = "48 kHz";
        Dot.Fill = MakeBrush("#FF5A6E");
        TitleText.Text = string.IsNullOrWhiteSpace(snapshot.MeetingTitle) ? "会议" : snapshot.MeetingTitle;
        ClockText.Text = snapshot.Elapsed.ToString(@"hh\:mm\:ss");
        StopButton.Visibility = Visibility.Visible;
        CancelButton.Content = "取消";
        FootText.Text = "结束会自动转写，之后在会议列表里出纪要";

        UpdateButtons();

        if (!IsVisible)
        {
            Show();
            UpdateLayout();
            var area = SystemParameters.WorkArea;
            Left = Math.Max(area.Left, area.Right - ActualWidth - 24);
            Top = Math.Max(area.Top, area.Bottom - ActualHeight - 24);
        }
    }

    private void UpdateButtons()
    {
        StopButton.IsEnabled = !_stopPending;
    }

    private async void OnStopClick(object sender, RoutedEventArgs e)
    {
        if (_stopPending) return;

        _stopPending = true;
        UpdateButtons();
        try
        {
            await _recorder.StopAsync();
        }
        finally
        {
            _stopPending = false;
            Apply(_recorder.Snapshot);
        }
    }

    private async void OnCancelClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _recorder.CancelAsync();
        }
        finally
        {
            Apply(_recorder.Snapshot);
        }
    }

    private void OnOpenClick(object sender, RoutedEventArgs e) => _showMain();

    private static Brush MakeBrush(string hex) =>
        (Brush)new BrushConverter().ConvertFromString(hex)!;

    private void Unsubscribe()
    {
        if (_disposed) return;
        _disposed = true;
        _recorder.Changed -= OnRecorderChanged;
    }

    public void Dispose()
    {
        Unsubscribe();
        if (!_disposed || IsLoaded)
        {
            try { Close(); } catch { /* 已关闭 */ }
        }
    }
}
