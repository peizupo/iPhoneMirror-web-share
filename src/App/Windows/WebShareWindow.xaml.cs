using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using IPhoneMirror.App.Localization;
using IPhoneMirror.App.Services;

namespace IPhoneMirror.App.Windows;

/// <summary>
/// 网页共享面板：显示服务状态、扫码/地址入口、实时统计与画质设置。
/// 服务本体在 MainWindow 构造时启动，这里只做展示与控制，不持有采集会话。
/// </summary>
public partial class WebShareWindow : Wpf.Ui.Controls.FluentWindow, INotifyPropertyChanged
{
    private readonly WebShareService? _service;
    private readonly DispatcherTimer _statsTimer;
    private string _selectedAddress;
    private string _footerHint = string.Empty;
    private bool _allowInput = true;
    private bool _suppressQualityEvent;

    public ObservableCollection<string> LanAddresses { get; }

    internal WebShareWindow(WebShareService? service)
    {
        _service = service;
        LanAddresses = new ObservableCollection<string>(ShareLinkQrCode.LanAddresses());
        _selectedAddress = LanAddresses.FirstOrDefault() ?? "127.0.0.1";
        InitializeComponent();
        DataContext = this;
        if (_service is not null) _allowInput = _service.InputEnabled;
        RefreshAddressPicker();
        RefreshQualitySelection();
        RefreshStatus();
        RefreshStats();
        _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _statsTimer.Tick += (_, _) => RefreshStats();
        _statsTimer.Start();
        LocalizationService.LanguageChanged += OnLanguageChanged;
        Closed += (_, _) =>
        {
            _statsTimer.Stop();
            LocalizationService.LanguageChanged -= OnLanguageChanged;
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    // ---------------- 状态

    public string StatusText => _service?.IsRunning == true
        ? LocalizationService.Get("WebShareStatusRunning")
        : LocalizationService.Get("WebShareStatusStopped");

    public string StatusDetail => _service?.IsRunning == true
        ? LocalizationService.Format("WebShareStatusRunningDetail", _service.Port)
        : LocalizationService.Get("WebShareStatusStoppedDetail");

    public Brush StatusBrush => _service?.IsRunning == true
        ? (Brush)FindResource("SuccessBrush")
        : (Brush)FindResource("MutedTextBrush");

    public string ToggleServiceText => _service?.IsRunning == true
        ? LocalizationService.Get("WebShareStop")
        : LocalizationService.Get("WebShareStart");

    // ---------------- 地址与二维码

    public string SelectedAddress
    {
        get => _selectedAddress;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || value == _selectedAddress) return;
            _selectedAddress = value;
            Raise();
            Raise(nameof(AddressText));
            Raise(nameof(QrCode));
        }
    }

    public string AddressText => $"http://{_selectedAddress}:{_service?.Port ?? 8765}";

    public BitmapSource? QrCode => ShareLinkQrCode.Create(AddressText);

    public Visibility AddressPickerVisibility =>
        LanAddresses.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility NoLanVisibility =>
        LanAddresses.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    // ---------------- 统计

    public string ViewerText => (_service?.ViewerCount ?? 0).ToString();

    public string FramesText
    {
        get
        {
            var frames = _service?.FramesPublished ?? 0;
            return frames > 9999 ? $"{frames / 1000}k" : frames.ToString();
        }
    }

    public string StreamText
    {
        get
        {
            if (_service?.IsRunning != true) return LocalizationService.Get("WebShareStreamIdle");
            return _service.HasFrame
                ? LocalizationService.Get("WebShareStreamLive")
                : LocalizationService.Get("WebShareStreamWaiting");
        }
    }

    // ---------------- 反控

    public bool AllowInput
    {
        get => _allowInput;
        set
        {
            if (_allowInput == value) return;
            _allowInput = value;
            if (_service is not null) _service.InputEnabled = value;
            Raise();
            Raise(nameof(InputNoteText));
        }
    }

    public string InputNoteText => _allowInput
        ? LocalizationService.Get("WebShareInputNoteOn")
        : LocalizationService.Get("WebShareInputNoteOff");

    public string FooterHint
    {
        get => string.IsNullOrEmpty(_footerHint)
            ? LocalizationService.Get("WebShareFooterHint")
            : _footerHint;
        private set
        {
            _footerHint = value;
            Raise();
        }
    }

    // ---------------- 刷新

    private void RefreshStatus()
    {
        Raise(nameof(StatusText));
        Raise(nameof(StatusDetail));
        Raise(nameof(StatusBrush));
        Raise(nameof(ToggleServiceText));
        Raise(nameof(StreamText));
        Raise(nameof(AddressText));
        Raise(nameof(QrCode));
        Raise(nameof(InputNoteText));
    }

    private void RefreshStats()
    {
        Raise(nameof(ViewerText));
        Raise(nameof(FramesText));
        Raise(nameof(StreamText));
    }

    private void RefreshAddressPicker()
    {
        Raise(nameof(AddressPickerVisibility));
        Raise(nameof(NoLanVisibility));
        Raise(nameof(AddressText));
        Raise(nameof(QrCode));
    }

    private void RefreshQualitySelection()
    {
        _suppressQualityEvent = true;
        var level = _service?.QualityLevel ?? "medium";
        QualityLowButton.IsChecked = level == "low";
        QualityMediumButton.IsChecked = level == "medium";
        QualityHighButton.IsChecked = level == "high";
        _suppressQualityEvent = false;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        _footerHint = string.Empty;
        RefreshStatus();
        Raise(nameof(FooterHint));
        Raise(nameof(ViewerText));
        Raise(nameof(FramesText));
    }

    // ---------------- 交互

    private void OnToggleServiceClick(object sender, RoutedEventArgs e)
    {
        if (_service is null) return;
        try
        {
            if (_service.IsRunning)
            {
                _service.Stop();
                FooterHint = LocalizationService.Get("WebShareStatusStoppedDetail");
            }
            else
            {
                _service.Start();
                FooterHint = LocalizationService.Format(
                    "WebShareStatusRunningDetail", _service.Port);
            }
        }
        catch (Exception error)
        {
            FooterHint = error.Message;
        }
        RefreshStatus();
        RefreshStats();
    }

    private void OnQualityClick(object sender, RoutedEventArgs e)
    {
        if (_suppressQualityEvent || _service is null) return;
        if (sender is not FrameworkElement { Tag: string level }) return;
        _service.SetQualityLevel(level);
        RefreshQualitySelection();
    }

    private void OnCopyAddressClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(AddressText);
            FooterHint = LocalizationService.Get("WebShareCopied");
        }
        catch (Exception error)
        {
            FooterHint = error.Message;
        }
    }

    private void OnOpenBrowserClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(AddressText) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            FooterHint = error.Message;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
