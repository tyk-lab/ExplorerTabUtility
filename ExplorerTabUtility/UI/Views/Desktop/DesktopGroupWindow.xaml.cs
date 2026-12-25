using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shell;
using System.Windows.Media;
using System.Windows.Threading;
using ExplorerTabUtility.Managers;
using ExplorerTabUtility.Models.DesktopGroups;
using ExplorerTabUtility.WinAPI;

namespace ExplorerTabUtility.UI.Views.Desktop;

public partial class DesktopGroupWindow : Window
{
    private readonly DesktopGroupManager _manager;
    private readonly DesktopGroupViewModel _viewModel;
    private readonly DispatcherTimer _rollTimer;
    private readonly DispatcherTimer _titleClickTimer;
    private readonly DispatcherTimer _searchTimer;
    private readonly Stopwatch _rollTime = new();
    private int _rollStart, _rollEnd, _visibleHeight;
    private ContextMenu? _menu;
    private int _interactionCount;
    private bool _dragOver;
    private bool _geometryBusy;
    private bool _closed;
    private bool _editingTitle;

    /// <summary>鼠标是否悬停在窗口上（由 WM_MOUSEMOVE/WM_MOUSELEAVE 驱动，驱动顶部按钮与滚动条淡入）。</summary>
    public static readonly DependencyProperty IsWindowHoveredProperty = DependencyProperty.Register(
        "IsWindowHovered", typeof(bool), typeof(DesktopGroupWindow), new PropertyMetadata(false));

    public bool IsWindowHovered
    {
        get => (bool)GetValue(IsWindowHoveredProperty);
        set => SetValue(IsWindowHoveredProperty, value);
    }

    internal DesktopGroupWindow(DesktopGroupManager manager, DesktopGroupViewModel viewModel)
    {
        _manager = manager;
        _viewModel = viewModel;
        _searchTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _searchTimer.Tick += (_, _) => ApplySearch();
        InitializeComponent();
        if (!Group.Appearance.EnableBlur)
        {
            // 默认纯半透明大圆角玻璃片：分层窗口按像素 alpha 直接透出壁纸（不模糊）。
            // AllowsTransparency 只能在句柄创建前设置，因此毛玻璃开关通过重建窗口生效。
            AllowsTransparency = true;
            WindowChrome.SetWindowChrome(this, null);
        }

        DataContext = viewModel;

        _rollTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _rollTimer.Tick += Roll_Tick;
        _titleClickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(GetDoubleClickTime()) };
        _titleClickTimer.Tick += (_, _) =>
        {
            _titleClickTimer.Stop();
            if (!_closed && !_geometryBusy)
                SetCollapsed(!Group.IsCollapsed);
        };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
            new Action(() => { if (IsAttached) ApplyDpiScale(); }));
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        UpdateTheme();
        UpdateViewMode();
        UpdateHeader();
    }

    internal DesktopGroupModel Group => _viewModel.Group;
    internal nint DesktopHost => _surface?.Host ?? 0;

    internal void CloseIfOpen()
    {
        if (!_closed)
            Close();
    }

    internal bool IsAttached => !_closed && _handle != 0 && _surface?.IsAlive == true
        && WinAPI.WinApi.IsWindow(_handle) && _surface.Owns(_handle);

    internal bool IsVisibleOnDesktop => IsAttached && WinAPI.WinApi.IsWindowVisible(_handle);

    internal void UpdateHeader()
    {
        Title = Group.Title;
        TitleText.Text = Group.Title;
        TitleText.ToolTip = Group.Title;
        PinButton.Content = Group.IsPinned ? "\uE77A" : "\uE718";
        ResizeGrip.Visibility = ResizeRight.Visibility = ResizeBottom.Visibility = Group.IsPinned
            ? Visibility.Collapsed : Visibility.Visible;
        UpdateFoldButton();
        Header.Cursor = Group.IsPinned ? Cursors.Arrow : Cursors.SizeAll;
        var hint = Group.IsPinned ? "解锁移动和缩放" : "锁定位置和大小，防止误拖";
        PinButton.ToolTip = hint;
        System.Windows.Automation.AutomationProperties.SetName(PinButton, hint);
    }

    internal void UpdateTheme()
    {
        var style = Group.Appearance.GlassStyle;
        var density = Group.Appearance.GlassDensity;
        var light = style == GlassStyle.Light;
        var translucent = density == GlassDensity.Translucent;
        var soft = density == GlassDensity.Soft;

        // 一体化玻璃底色（无标题栏分层）；通透 / 适中 / 柔和 三档。
        Color tint;
        byte alpha;
        if (Group.Appearance.EnableBlur)
        {
            // 毛玻璃模式：底色叠加在 DWM 亚克力之上，浓度取中低档。
            double content;
            switch (style)
            {
                case GlassStyle.Light:
                    tint = Color.FromRgb(0xF4, 0xF5, 0xF8);
                    content = translucent ? 0.62 : soft ? 0.70 : 0.66;
                    break;
                case GlassStyle.Ultra:
                    tint = Color.FromRgb(0x80, 0x84, 0x88);
                    content = translucent ? 0.06 : soft ? 0.16 : 0.10;
                    break;
                case GlassStyle.Dark:
                    tint = Color.FromRgb(0x16, 0x18, 0x1D);
                    content = translucent ? 0.62 : soft ? 0.70 : 0.66;
                    break;
                default:
                    tint = Color.FromRgb(0x68, 0x6C, 0x74);
                    content = translucent ? 0.42 : soft ? 0.50 : 0.46;
                    break;
            }

            if (!_glassBackdrop)
            {
                // 毛玻璃请求失败兜底：抬高不透明度，保证非分层窗口下文字可读。
                content = Math.Max(0.45, content);
            }

            alpha = (byte)Math.Round(content * 255, MidpointRounding.AwayFromZero);
        }
        else
        {
            // 纯半透明玻璃片（默认）：壁纸清晰透出不被糊掉；底色约 #5E22262C~#6650555E。
            (tint, alpha) = style switch
            {
                GlassStyle.Light => (Color.FromRgb(0xF4, 0xF5, 0xF8),
                    translucent ? (byte)0x5A : soft ? (byte)0x74 : (byte)0x66),
                GlassStyle.Ultra => (Color.FromRgb(0x80, 0x84, 0x88),
                    translucent ? (byte)0x14 : soft ? (byte)0x28 : (byte)0x1E),
                GlassStyle.Dark => (Color.FromRgb(0x22, 0x26, 0x2C),
                    translucent ? (byte)0x5A : soft ? (byte)0x74 : (byte)0x66),
                _ => (Color.FromRgb(0x50, 0x55, 0x5E),
                    translucent ? (byte)0x5A : soft ? (byte)0x70 : (byte)0x64),
            };
        }

        var background = tint;
        background.A = alpha;
        // 纯半透明模式无描边无投影；毛玻璃模式保留极微弱边缘。
        Frame.BorderThickness = new Thickness(Group.Appearance.EnableBlur && _glassBackdrop ? 1 : 0);
        ApplyImmersiveDarkMode(!light);

        if (SystemParameters.HighContrast)
        {
            Resources["DesktopGroupBackground"] = SystemColors.WindowBrush;
            Resources["DesktopGroupText"] = SystemColors.WindowTextBrush;
            Resources["DesktopGroupTextHalo"] = new System.Windows.Media.Effects.DropShadowEffect { Opacity = 0 };
            Resources["DesktopGroupBorder"] = SystemColors.WindowTextBrush;
            Resources["DesktopGroupHover"] = SystemColors.ControlBrush;
        }
        else
        {
            Resources["DesktopGroupBackground"] = new SolidColorBrush(background);
            Resources["DesktopGroupText"] = new SolidColorBrush(light
                ? Color.FromRgb(0x1A, 0x1D, 0x24) : Color.FromRgb(0xF5, 0xF7, 0xFA));
            // 极柔和的文字暗阴影，任何壁纸下保持锐利可读。
            Resources["DesktopGroupTextHalo"] = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = light ? Colors.White : Colors.Black,
                ShadowDepth = 1,
                BlurRadius = 3,
                Opacity = 0.55
            };
            // 极微弱透明边缘，避免生硬厚边框感。
            Resources["DesktopGroupBorder"] = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255));
            // 悬停：极柔和的浅白半透明圆角高亮。
            Resources["DesktopGroupHover"] = new SolidColorBrush(light
                ? Color.FromArgb(72, 27, 38, 58) : Color.FromArgb(41, 255, 255, 255));
        }
    }

    private void ApplyImmersiveDarkMode(bool dark)
    {
        // 纯半透明分层窗口无需 DWM 深色模式属性。
        if (_handle == 0 || !Group.Appearance.EnableBlur)
            return;

        var value = dark ? 1 : 0;
        WinApi.DwmSetWindowAttribute(_handle, WinApi.DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int));
    }

    internal void ShowError(string message)
    {
        if (_closed)
            return;

        NoticeText.Text = message;
        Notice.Visibility = Visibility.Visible;
        if (Group.IsCollapsed)
            SetCollapsed(false);
    }

    internal void RefreshItems() => _viewModel.Refresh();
    internal void MappingChanged() => _viewModel.MappingChanged();

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName?.Length > 0 && e.PropertyName != nameof(DesktopGroupViewModel.MappingStatus)
            && e.PropertyName != nameof(DesktopGroupViewModel.OverflowCount))
            return;

        MappingNotice.Visibility = _viewModel.MappingStatus == null ? Visibility.Collapsed : Visibility.Visible;
        Overflow.Visibility = _viewModel.OverflowCount == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void PinButton_Click(object sender, RoutedEventArgs e) => TogglePin();

    // 图钉纯粹锁定位置与大小；展开/缩回只由用户手动点击控制。
    private void TogglePin()
    {
        Group.IsPinned = !Group.IsPinned;
        UpdateHeader();
        _manager.QueueSave();
    }

    private int CollapsedHeight => DesktopGroupPlacement.Scale(DesktopGroupPlacement.HeaderHeight, 96, _monitor.Dpi);

    private void TitleText_ToolTipOpening(object sender, ToolTipEventArgs e)
    {
        var dpi = VisualTreeHelper.GetDpi(TitleText);
        var typeface = new Typeface(TitleText.FontFamily, TitleText.FontStyle,
            TitleText.FontWeight, TitleText.FontStretch);
        var text = new FormattedText(TitleText.Text, TitleText.Language.GetSpecificCulture(),
            TitleText.FlowDirection, typeface, TitleText.FontSize, TitleText.Foreground, dpi.PixelsPerDip);

        // 布局会将文字宽度取整到屏幕像素，比较时采用相同精度。
        e.Handled = Math.Round(text.Width * dpi.DpiScaleX) <= TitleText.ActualWidth * dpi.DpiScaleX;
    }

    private void TitleText_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2)
            return;

        // 双击标题原地重命名，不再触发标题栏的双击缩回。
        e.Handled = true;
        BeginTitleEdit();
    }

    internal void BeginTitleEdit()
    {
        if (_editingTitle || _closed)
            return;

        _titleClickTimer.Stop();
        DesktopSurface.SetActivationAllowed(_handle, true);
        if (!IsActive)
            Activate();
        if (!IsActive)
        {
            DesktopSurface.SetActivationAllowed(_handle, false);
            return;
        }

        _editingTitle = true;
        TitleEditor.Text = Group.Title;
        TitleText.Visibility = Visibility.Collapsed;
        TitleEditor.Visibility = Visibility.Visible;
        TitleEditor.UpdateLayout();
        TitleEditor.Focus();
        if (_editingTitle && Keyboard.Focus(TitleEditor) == TitleEditor)
            TitleEditor.SelectAll();
        else
            CancelTitleEdit();
    }

    private void TitleEditor_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelTitleEdit();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitTitleEdit();
        }
    }

    private void TitleEditor_LostFocus(object sender, RoutedEventArgs e) => CommitTitleEdit();

    private void CommitTitleEdit()
    {
        if (!_editingTitle)
            return;

        _editingTitle = false;
        if (_closed)
            return;

        var name = TitleEditor.Text.Trim();
        EndTitleEdit();
        if (string.IsNullOrEmpty(name) || name == Group.Title)
            return;

        Group.Title = name;
        UpdateHeader();
        _manager.QueueSave();
    }

    private void CancelTitleEdit()
    {
        if (!_editingTitle)
            return;

        _editingTitle = false;
        EndTitleEdit();
    }

    private void EndTitleEdit()
    {
        DesktopSurface.SetActivationAllowed(_handle, false);
        TitleEditor.Visibility = Visibility.Collapsed;
        TitleText.Visibility = Visibility.Visible;
    }

    protected override void OnDeactivated(EventArgs e)
    {
        CommitTitleEdit();
        base.OnDeactivated(e);
    }

    private void FoldButton_Click(object sender, RoutedEventArgs e)
    {
        // 按钮自身已吞掉鼠标事件，不会触达标题栏拖动/双击检测；此处立即切换并终止路由。
        e.Handled = true;
        _titleClickTimer.Stop();
        SetCollapsed(!Group.IsCollapsed);
    }

    private void UpdateFoldButton()
    {
        // E70D 向下箭头（已缩回，点击展开）；E70E 向上箭头（已展开，点击缩回）。
        FoldButton.Content = Group.IsCollapsed ? "\uE70D" : "\uE70E";
        var hint = Group.IsCollapsed ? "展开分组" : "缩回分组";
        FoldButton.ToolTip = hint;
        System.Windows.Automation.AutomationProperties.SetName(FoldButton, hint);
    }

    internal void SetCollapsed(bool collapsed)
    {
        if (Group.IsCollapsed == collapsed)
            return;

        Group.IsCollapsed = collapsed;
        UpdateFoldButton();
        _manager.QueueSave();
        if (collapsed)
        {
            CloseSearch();
        }
        else
        {
            Contents.Visibility = Visibility.Visible;
            if (!_viewModel.IsPortal || _viewModel.MappingStatus != null)
                RefreshItems();
        }

        _rollStart = _visibleHeight;
        _rollEnd = collapsed ? CollapsedHeight : _currentBounds.Height;
        _rollTime.Restart();
        _rollTimer.Start();
    }

    private void Roll_Tick(object? sender, EventArgs e)
    {
        var progress = Math.Min(1, _rollTime.Elapsed.TotalMilliseconds / 150);
        var easing = 1 - (1 - progress) * (1 - progress);
        Position(_rollStart + (int)Math.Round((_rollEnd - _rollStart) * easing));
        if (progress >= 1)
        {
            _rollTimer.Stop();
            Contents.Visibility = Group.IsCollapsed ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void DismissNotice_Click(object sender, RoutedEventArgs e) => Notice.Visibility = Visibility.Collapsed;

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _rollTimer.Stop();
        _titleClickTimer.Stop();
        _searchTimer.Stop();
        if (_menu != null)
            _menu.IsOpen = false;

        ClearInsertionMarker();
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _viewModel.Dispose();
        base.OnClosed(e);
    }
}
