using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

[assembly: System.Reflection.AssemblyVersion(FlashDesktop.ReleaseVersion)]
[assembly: System.Reflection.AssemblyFileVersion(FlashDesktop.ReleaseVersion + ".0")]
[assembly: System.Reflection.AssemblyInformationalVersion(FlashDesktop.ReleaseVersion)]

internal sealed class FlashDesktop : Window
{
    private static readonly Brush Canvas = MakeLinearGradient(0xF1F5FB, 0xE7EEF8, true);
    private static readonly Brush SurfaceFill = Paint(0xFFFFFF);
    private static readonly Brush SubtleFill = Paint(0xF8FAFC);
    private static readonly Brush Ink = Paint(0x0F172A);
    private static readonly Brush SecondaryInk = Paint(0x334155);
    private static readonly Brush Muted = Paint(0x64748B);
    private static readonly Brush Line = Paint(0xE2E8F0);
    private static readonly Brush SoftLine = Paint(0xEEF2F6);
    private static readonly Brush Blue = Paint(0x2563EB);
    private static readonly Brush BlueDark = Paint(0x1D4ED8);
    private static readonly Brush BlueTint = Paint(0xEFF6FF);
    private static readonly Brush BlueBorder = Paint(0xBFDBFE);
    private static readonly Brush Red = Paint(0xE11D48);
    private static readonly Brush RedTint = Paint(0xFFF1F2);
    private static readonly Brush RedBorder = Paint(0xFECDD3);
    private static readonly Brush Green = Paint(0x059669);
    private static readonly Brush GreenTint = Paint(0xECFDF5);
    private static readonly Brush GreenBorder = Paint(0xA7F3D0);
    private static readonly Brush Amber = Paint(0xB45309);
    private static readonly Brush AmberTint = Paint(0xFFFBEB);
    private static readonly Brush AmberBorder = Paint(0xFDE68A);
    private static readonly Brush White = Brushes.White;
    private static readonly ResourceDictionary Theme = LoadTheme();

    internal const string ReleaseVersion = "5.0.0";
    private const int LogLimit = 160000;
    private const int RebootFollowSeconds = 60;

    private readonly FlashOperations operations;
    private readonly DesktopToolSession session;
    private readonly DispatcherTimer deviceTimer;
    private readonly StackPanel[] pages = new StackPanel[4];
    private readonly Button[] navigation = new Button[4];
    private readonly List<KeyValuePair<Button, bool>> rebootButtons = new List<KeyValuePair<Button, bool>>();
    private readonly object logGate = new object();
    private readonly StringBuilder pendingLog = new StringBuilder();
    private bool logPosted;

    private TextBlock activityText, deviceText, probeWarning, planText, rebootText, customTargetText, flashModeHint;
    private Border activityBadge, deviceStatusPill, probeWarningCard, rebootTargetBanner, customTargetBanner;
    private Ellipse activityDot;
    private TextBox logBox, folderPath, flashPayloadPath, flashOutputPath, unpackPayloadPath, unpackOutputPath, customImagePath;
    private Button copyLog, preflightButton, keepButton, wipeButton, unpackButton, setupAdb, detectConnection, customFlashButton;
    private ComboBox devicePicker, customPartition;
    private RadioButton standardFlashMode, allFastbootdFlashMode;
    private ListView planList;
    private StackPanel folderFields, payloadFields;
    private ScrollViewer mainScroll;
    private DeviceStatus[] devices = new DeviceStatus[0];
    private string selectedKey, probeIssue, rebootSerial;
    private ConnectionMode rebootMode;
    private long rebootFollowDeadline;
    private bool rebootAwaitingSameModeDeparture;
    private bool firstNonemptySnapshot = true, autoSelected, updatingPicker, lostSelection, deviceFresh, adbUsbOpenFailed;
    private bool payloadSource, working, confirming, closingAfterProbe, closed, probing;
    private Task probe;
    private FlashPlan plan;

    internal FlashDesktop(FlashOperations operations) : this(operations, null) { }

    internal FlashDesktop(FlashOperations operations, DesktopToolSession session)
    {
        if (operations == null) throw new ArgumentNullException("operations");
        this.operations = operations;
        this.session = session;
        Resources.MergedDictionaries.Add(Theme);
        Title = "欧加真刷机工具";
        Width = 1190;
        Height = 760;
        MinWidth = 790;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Canvas;
        Foreground = Ink;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
        FontSize = 13;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);
        Content = BuildLayout();
        ShowPage(0);
        SetActivity("就绪", Muted, SubtleFill);
        UpdateControls();

        deviceTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
        deviceTimer.Interval = TimeSpan.FromSeconds(3);
        deviceTimer.Tick += delegate { StartProbe(); };
        Loaded += delegate
        {
            deviceTimer.Start();
            StartProbe();
            navigation[0].Focus();
        };
        Closing += OnClosing;
        Closed += delegate
        {
            closed = true;
            deviceTimer.Stop();
        };
    }

    private async void OnClosing(object sender, CancelEventArgs e)
    {
        if (working || confirming || closingAfterProbe)
        {
            e.Cancel = true;
            return;
        }
        Task pending = probe;
        if (pending == null || pending.IsCompleted) return;

        // 等探测释放会话后再退出，避免与 Main 中的 Dispose 竞争。
        e.Cancel = true;
        closingAfterProbe = true;
        SetActivity("等待设备探测结束…", Muted, SubtleFill);
        UpdateControls();
        await pending;
        closingAfterProbe = false;
        Close();
    }

    private Grid BuildLayout()
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(60) });
        root.RowDefinitions.Add(new RowDefinition());

        var header = new DockPanel { LastChildFill = true };
        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        activityDot = new Ellipse
        {
            Width = 8, Height = 8, Fill = Muted,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0)
        };
        activityText = Text("", 12.5, Muted);
        activityText.FontWeight = FontWeights.SemiBold;
        activityText.VerticalAlignment = VerticalAlignment.Center;
        statusRow.Children.Add(activityDot);
        statusRow.Children.Add(activityText);

        activityBadge = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(13, 6, 14, 6),
            BorderThickness = new Thickness(1),
            BorderBrush = Line,
            Background = SubtleFill,
            VerticalAlignment = VerticalAlignment.Center,
            Child = statusRow
        };
        DockPanel.SetDock(activityBadge, Dock.Right);
        header.Children.Add(activityBadge);

        var identity = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var mark = new Border
        {
            Width = 38, Height = 38,
            Background = MakeLinearGradient(0x3B82F6, 0x1D4ED8, true),
            CornerRadius = new CornerRadius(11),
            Effect = SoftShadow(0x2563EB, 14, 3, 0.28),
            Child = BuildIcon("\uE945", 18, White)
        };
        ((TextBlock)mark.Child).HorizontalAlignment = HorizontalAlignment.Center;
        identity.Children.Add(mark);

        var titleStack = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var titleLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var name = Heading("欧加真刷机工具", 17.5);
        name.VerticalAlignment = VerticalAlignment.Center;
        titleLine.Children.Add(name);
        var versionPill = new Border
        {
            Background = BlueTint, BorderBrush = BlueBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999), Padding = new Thickness(7, 1, 7, 1),
            Margin = new Thickness(8, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            Child = Text("V" + ReleaseVersion, 11, BlueDark)
        };
        ((TextBlock)versionPill.Child).FontWeight = FontWeights.SemiBold;
        titleLine.Children.Add(versionPill);
        titleStack.Children.Add(titleLine);
        titleStack.Children.Add(Text("ColorOS · realme UI · OnePlus 固件安全刷写工作台", 11.5, Muted));
        identity.Children.Add(titleStack);
        header.Children.Add(identity);

        root.Children.Add(new Border
        {
            Background = SurfaceFill,
            BorderBrush = Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(20, 0, 20, 0),
            Effect = SoftShadow(0x0F172A, 12, 2, 0.04),
            Child = header
        });

        var body = new Grid { Margin = new Thickness(12, 11, 12, 11) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(142) });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(280) });
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        var leftRail = new DockPanel { LastChildFill = false };
        var nav = new StackPanel();
        var navLabel = Text("功能导航", 11.5, Muted);
        navLabel.FontWeight = FontWeights.SemiBold;
        navLabel.Margin = new Thickness(10, 2, 0, 8);
        nav.Children.Add(navLabel);
        string[] labels = { "刷机", "解包", "重启", "镜像刷入" };
        string[] symbols = { "\uE945", "\uE838", "\uE72C", "\uE898" };
        for (int i = 0; i < labels.Length; i++)
        {
            int page = i;
            Button link = MakeNavButton(labels[i], symbols[i]);
            link.Click += delegate { ShowPage(page); };
            navigation[i] = link;
            nav.Children.Add(link);
        }
        DockPanel.SetDock(nav, Dock.Top);
        leftRail.Children.Add(nav);

        var guardCard = new Border
        {
            Background = SubtleFill,
            BorderBrush = SoftLine,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 9, 10, 9)
        };
        var guardStack = new StackPanel();
        var guardTitle = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        guardTitle.Children.Add(BuildIcon("\uE83D", 12, BlueDark));
        var guardHeading = Text("安全隔离机制", 11.5, SecondaryInk);
        guardHeading.FontWeight = FontWeights.SemiBold;
        guardHeading.Margin = new Thickness(5, 0, 0, 0);
        guardTitle.Children.Add(guardHeading);
        guardStack.Children.Add(guardTitle);
        var guardDesc = Text("序列号与模式双重锁定\n私有 ADB 端口 · 退出即清理", 11, Muted);
        guardDesc.LineHeight = 16;
        guardDesc.TextWrapping = TextWrapping.Wrap;
        guardStack.Children.Add(guardDesc);
        guardCard.Child = guardStack;
        DockPanel.SetDock(guardCard, Dock.Bottom);
        leftRail.Children.Add(guardCard);

        body.Children.Add(Surface(leftRail, new Thickness(10, 12, 10, 10)));

        pages[0] = BuildFlashPage();
        pages[1] = BuildUnpackPage();
        pages[2] = BuildRebootPage();
        pages[3] = BuildCustomFlashPage();
        var pageHost = new Grid();
        foreach (StackPanel page in pages) pageHost.Children.Add(page);
        mainScroll = new ScrollViewer
        {
            Content = pageHost,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false
        };
        var main = Surface(mainScroll, new Thickness(0));
        main.Margin = new Thickness(10, 0, 10, 0);
        Grid.SetColumn(main, 1);
        body.Children.Add(main);

        var right = new Grid();
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 156 });
        Grid.SetColumn(right, 2);
        body.Children.Add(right);
        var devicesScroll = new ScrollViewer
        {
            Content = BuildDevices(),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false
        };
        Border devicesSurface = Surface(devicesScroll, new Thickness(12, 10, 12, 10));
        right.Children.Add(devicesSurface);
        var log = Surface(BuildLog(), new Thickness(12, 10, 12, 10));
        log.Margin = new Thickness(0, 10, 0, 0);
        Grid.SetRow(log, 1);
        right.Children.Add(log);
        right.SizeChanged += delegate
        {
            if (right.ActualHeight > 0)
                devicesSurface.MaxHeight = Math.Max(108, right.ActualHeight - 168);
        };
        return root;
    }

    private StackPanel BuildFlashPage()
    {
        var page = Page("刷机", "从已解包镜像文件夹或 payload.bin 生成固定清单，按引导阶段 → fastbootd → 动态分区顺序安全写入。");

        var sourceCard = SubCard();
        var sourceStack = new StackPanel();
        var sourceHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        sourceHeader.Children.Add(SectionHeading("镜像来源", "\uE8B7"));
        sourceStack.Children.Add(sourceHeader);

        var segmentedTrack = new Border
        {
            Background = Paint(0xEEF2F6),
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(4),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 14)
        };
        var sources = new WrapPanel();
        var imageFolder = new RadioButton
        {
            Content = "镜像文件夹", GroupName = "镜像来源", IsChecked = true,
            Style = (Style)Theme["SegmentedRadioStyle"], Margin = new Thickness(0, 0, 4, 0)
        };
        var payloadFile = new RadioButton
        {
            Content = "payload.bin", GroupName = "镜像来源",
            Style = (Style)Theme["SegmentedRadioStyle"]
        };
        sources.Children.Add(imageFolder);
        sources.Children.Add(payloadFile);
        segmentedTrack.Child = sources;
        sourceStack.Children.Add(segmentedTrack);

        folderFields = new StackPanel();
        payloadFields = new StackPanel { Visibility = Visibility.Collapsed };
        folderFields.Children.Add(PathField("镜像文件夹", false, false, out folderPath));
        payloadFields.Children.Add(PathField("payload.bin 文件", true, false, out flashPayloadPath));
        payloadFields.Children.Add(PathField("空的解包输出目录", false, true, out flashOutputPath));
        sourceStack.Children.Add(folderFields);
        sourceStack.Children.Add(payloadFields);

        preflightButton = MakeButton("预检", "\uE9D9");
        SetMainButton(preflightButton, true);
        preflightButton.HorizontalAlignment = HorizontalAlignment.Left;
        preflightButton.Margin = new Thickness(0, 2, 0, 0);
        preflightButton.Click += delegate { Preflight(); };
        sourceStack.Children.Add(preflightButton);
        sourceCard.Child = sourceStack;
        page.Children.Add(sourceCard);

        var planCard = SubCard();
        planCard.Margin = new Thickness(0, 14, 0, 0);
        var planStack = new StackPanel();
        planStack.Children.Add(SectionHeading("镜像清单与执行", "\uE8FD"));
        planText = Text("", 12.5, Muted);
        planText.TextWrapping = TextWrapping.Wrap;
        planText.Margin = new Thickness(0, 6, 0, 10);
        planStack.Children.Add(planText);

        var columns = new GridView();
        columns.ColumnHeaderContainerStyle = (Style)Theme["GridHeaderStyle"];
        columns.Columns.Add(new GridViewColumn
        {
            Header = "分区", Width = 124,
            CellTemplate = (DataTemplate)Theme["PartitionCellTemplate"]
        });
        columns.Columns.Add(new GridViewColumn
        {
            Header = "类别", Width = 88,
            CellTemplate = (DataTemplate)Theme["GroupBadgeCellTemplate"]
        });
        columns.Columns.Add(new GridViewColumn
        {
            Header = "镜像路径", Width = 310,
            CellTemplate = (DataTemplate)Theme["PathCellTemplate"]
        });
        planList = new ListView
        {
            View = columns,
            Style = (Style)Theme["ModernListViewStyle"],
            ItemContainerStyle = (Style)Theme["ModernListViewItemStyle"],
            Height = 168,
            Margin = new Thickness(0, 0, 0, 10),
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetName(planList, "预检镜像清单");
        ScrollViewer.SetHorizontalScrollBarVisibility(planList, ScrollBarVisibility.Auto);
        planStack.Children.Add(planList);

        var modeCaption = Text("刷写模式", 12, SecondaryInk);
        modeCaption.FontWeight = FontWeights.Medium;
        modeCaption.Margin = new Thickness(0, 0, 0, 6);
        planStack.Children.Add(modeCaption);
        var modeTrack = new Border
        {
            Background = Paint(0xEEF2F6),
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(4),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 7)
        };
        var modeOptions = new WrapPanel();
        standardFlashMode = new RadioButton
        {
            Content = "标准（现有流程）", GroupName = "刷写模式", IsChecked = true,
            Style = (Style)Theme["SegmentedRadioStyle"], Margin = new Thickness(0, 0, 4, 0)
        };
        allFastbootdFlashMode = new RadioButton
        {
            Content = "全部在 fastbootd", GroupName = "刷写模式",
            Style = (Style)Theme["SegmentedRadioStyle"]
        };
        AutomationProperties.SetName(standardFlashMode, "标准刷写模式");
        AutomationProperties.SetName(allFastbootdFlashMode, "全部在 fastbootd 刷入");
        modeOptions.Children.Add(standardFlashMode);
        modeOptions.Children.Add(allFastbootdFlashMode);
        modeTrack.Child = modeOptions;
        planStack.Children.Add(modeTrack);
        flashModeHint = Text("", 11.5, Muted);
        flashModeHint.TextWrapping = TextWrapping.Wrap;
        flashModeHint.Margin = new Thickness(0, 0, 0, 10);
        planStack.Children.Add(flashModeHint);
        standardFlashMode.Checked += delegate { UpdateFlashModeHint(); };
        allFastbootdFlashMode.Checked += delegate { UpdateFlashModeHint(); };
        UpdateFlashModeHint();

        var actions = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
        keepButton = MakeButton("保留数据刷入", "\uE896");
        keepButton.Margin = new Thickness(0, 0, 10, 6);
        SetMainButton(keepButton, true);
        keepButton.Click += delegate { StartFlash(false); };
        actions.Children.Add(keepButton);

        wipeButton = MakeButton("清除数据刷入", "\uE74D");
        wipeButton.Style = (Style)Theme["DangerOutlineButtonStyle"];
        wipeButton.Margin = new Thickness(0, 0, 0, 6);
        wipeButton.Click += delegate { StartFlash(true); };
        actions.Children.Add(wipeButton);
        planStack.Children.Add(actions);

        AddNote(planStack, "刷入起始模式始终为 Bootloader Fastboot；「全部在 fastbootd」会在进入 fastbootd 后执行全部刷写。请确认镜像与机型匹配，并先备份。", Amber);
        planCard.Child = planStack;
        page.Children.Add(planCard);

        imageFolder.Checked += delegate { SetSource(false); };
        payloadFile.Checked += delegate { SetSource(true); };
        folderPath.TextChanged += delegate { InvalidatePlan(); };
        flashPayloadPath.TextChanged += delegate { InvalidatePlan(); };
        flashOutputPath.TextChanged += delegate { InvalidatePlan(); };
        InvalidatePlan();
        return page;
    }

    private StackPanel BuildUnpackPage()
    {
        var page = Page("解包", "提取 payload.bin 内的全部分区镜像并执行完整性校验，全程仅写入本地空目录，不触碰手机。");
        var card = SubCard();
        var stack = new StackPanel();
        stack.Children.Add(SectionHeading("解包参数配置", "\uE838"));
        var spacer = new Border { Height = 10 };
        stack.Children.Add(spacer);
        stack.Children.Add(PathField("payload.bin 文件", true, false, out unpackPayloadPath));
        stack.Children.Add(PathField("空的解包输出目录", false, true, out unpackOutputPath));
        unpackButton = MakeButton("开始解包", "\uE838");
        SetMainButton(unpackButton, true);
        unpackButton.HorizontalAlignment = HorizontalAlignment.Left;
        unpackButton.Margin = new Thickness(0, 4, 0, 10);
        unpackButton.Click += delegate { Unpack(); };
        stack.Children.Add(unpackButton);
        AddNote(stack, "输出目录必须为空文件夹，以防止覆盖或混入旧固件镜像。", Muted);
        card.Child = stack;
        page.Children.Add(card);

        unpackPayloadPath.TextChanged += delegate { UpdateControls(); };
        unpackOutputPath.TextChanged += delegate { UpdateControls(); };
        return page;
    }

    private StackPanel BuildRebootPage()
    {
        var page = Page("重启", "向已锁定序列号的设备发送模式切换指令，并在 60 秒内自动追踪同序列号目标重连。");

        rebootText = Text("未选择设备", 12.5, Muted);
        rebootText.FontWeight = FontWeights.SemiBold;
        rebootText.TextWrapping = TextWrapping.Wrap;
        rebootTargetBanner = MakeTargetBanner("\uE8EA", rebootText);
        page.Children.Add(rebootTargetBanner);

        foreach (bool adb in new[] { true, false })
        {
            var groupCard = SubCard();
            groupCard.Margin = new Thickness(0, adb ? 0 : 12, 0, 0);
            var groupStack = new StackPanel();
            groupStack.Children.Add(SectionHeading(adb ? "ADB 模式重启指令" : "Fastboot / fastbootd 模式重启指令", adb ? "\uE839" : "\uE945"));
            var hint = Text(adb ? "适用于已开启 USB 调试并完成授权的系统 / Recovery 连接。" : "适用于处于 Bootloader Fastboot 或用户态 fastbootd 的设备。", 11.5, Muted);
            hint.TextWrapping = TextWrapping.Wrap;
            hint.Margin = new Thickness(0, 4, 0, 10);
            groupStack.Children.Add(hint);

            var grid = new UniformGrid { Columns = 2 };
            var groupButtons = new Button[4];
            groupButtons[0] = AddRebootButton(grid, adb, 0, "进入 fastbootd", "用户态动态分区刷写模式", "\uE945", "fastbootd");
            groupButtons[1] = AddRebootButton(grid, adb, 1, "进入 Bootloader", "底层引导 Fastboot 起始模式", "\uE72C", "bootloader");
            groupButtons[2] = AddRebootButton(grid, adb, 2, "进入 Recovery", "官方恢复环境与格式化清理", "\uE90F", "recovery");
            groupButtons[3] = AddRebootButton(grid, adb, 3, "重启到系统", "正常引导启动进入桌面系统", "\uE7E8", "system");
            grid.SizeChanged += delegate
            {
                int cols = grid.ActualWidth > 0 && grid.ActualWidth < 380 ? 1 : 2;
                if (grid.Columns != cols) grid.Columns = cols;
                for (int idx = 0; idx < groupButtons.Length; idx++)
                {
                    if (cols == 1)
                        groupButtons[idx].Margin = new Thickness(0, 0, 0, idx < 3 ? 6 : 0);
                    else
                    {
                        bool left = (idx % 2) == 0;
                        groupButtons[idx].Margin = new Thickness(left ? 0 : 5, 0, left ? 5 : 0, idx < 2 ? 8 : 0);
                    }
                }
            };
            groupStack.Children.Add(grid);
            groupCard.Child = groupStack;
            page.Children.Add(groupCard);
        }
        return page;
    }

    private Button AddRebootButton(Panel container, bool adb, int slot, string label, string subtitle, string glyph, string destination)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());

        var iconBadge = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(9),
            Background = BlueTint, BorderBrush = BlueBorder, BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0),
            Child = BuildIcon(glyph, 15, BlueDark)
        };
        ((TextBlock)iconBadge.Child).HorizontalAlignment = HorizontalAlignment.Center;
        row.Children.Add(iconBadge);

        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var title = Text(label, 13, Ink);
        title.FontWeight = FontWeights.SemiBold;
        title.TextWrapping = TextWrapping.Wrap;
        texts.Children.Add(title);
        var sub = Text(subtitle, 11, Muted);
        sub.TextWrapping = TextWrapping.Wrap;
        sub.Margin = new Thickness(0, 2, 0, 0);
        texts.Children.Add(sub);
        Grid.SetColumn(texts, 1);
        row.Children.Add(texts);

        bool leftCol = (slot % 2) == 0;
        bool topRow = slot < 2;
        var button = new Button
        {
            Style = (Style)Theme["RebootCardButtonStyle"],
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(leftCol ? 0 : 5, 0, leftCol ? 5 : 0, topRow ? 8 : 0),
            Content = row
        };
        AutomationProperties.SetName(button, (adb ? "ADB " : "Fastboot ") + label);
        button.Click += delegate { StartReboot(adb, label, destination); };
        rebootButtons.Add(new KeyValuePair<Button, bool>(button, adb));
        container.Children.Add(button);
        return button;
    }

    private StackPanel BuildCustomFlashPage()
    {
        var page = Page("刷入自定义镜像", "向处于 Bootloader Fastboot 或 fastbootd 模式的设备单独写入指定分区镜像（不自动切槽、不擦除数据、不自动重启）。");

        customTargetText = Text("未选择 Fastboot / fastbootd 设备", 12.5, Muted);
        customTargetText.FontWeight = FontWeights.SemiBold;
        customTargetText.TextWrapping = TextWrapping.Wrap;
        customTargetBanner = MakeTargetBanner("\uE898", customTargetText);
        page.Children.Add(customTargetBanner);

        var card = SubCard();
        var stack = new StackPanel();
        stack.Children.Add(SectionHeading("单分区写入参数", "\uE74C"));

        var captionRow = new DockPanel { Margin = new Thickness(0, 12, 0, 6) };
        var captionHint = Text("可手输或下拉选择", 11.5, Muted);
        DockPanel.SetDock(captionHint, Dock.Right);
        captionRow.Children.Add(captionHint);
        var caption = Text("目标分区名", 12, SecondaryInk);
        caption.FontWeight = FontWeights.Medium;
        captionRow.Children.Add(caption);
        stack.Children.Add(captionRow);

        customPartition = new ComboBox
        {
            Style = (Style)Theme["ModernComboBoxStyle"],
            ItemContainerStyle = (Style)Theme["ModernComboBoxItemStyle"],
            IsEditable = true,
            IsTextSearchEnabled = false,
            MinHeight = 38,
            Margin = new Thickness(0, 0, 0, 12),
            ItemsSource = new[] { "init_boot", "recovery", "boot" }
        };
        AutomationProperties.SetLabeledBy(customPartition, caption);
        customPartition.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler(delegate { UpdateControls(); }), true);
        customPartition.SelectionChanged += delegate { UpdateControls(); };
        stack.Children.Add(customPartition);

        stack.Children.Add(PathField("镜像文件路径", true, false, out customImagePath, "镜像文件 (*.img)|*.img|所有文件 (*.*)|*.*"));
        customImagePath.TextChanged += delegate { UpdateControls(); };

        customFlashButton = MakeButton("刷入镜像", "\uE898");
        SetMainButton(customFlashButton, true);
        customFlashButton.HorizontalAlignment = HorizontalAlignment.Left;
        customFlashButton.Margin = new Thickness(0, 4, 0, 10);
        customFlashButton.Click += delegate { StartCustomFlash(); };
        stack.Children.Add(customFlashButton);

        AddNote(stack, "常见用途：刷入修补后的 init_boot / boot 或第三方 recovery。请确保分区名与镜像严格对应。", Amber);
        card.Child = stack;
        page.Children.Add(card);
        return page;
    }

    private StackPanel BuildDevices()
    {
        var panel = new StackPanel();
        var topRow = new DockPanel { Margin = new Thickness(0, 0, 0, 7) };
        topRow.Children.Add(SectionHeading("设备连接", "\uE8EA"));
        panel.Children.Add(topRow);

        deviceText = Text("正在探测…", 12, Muted);
        deviceText.FontWeight = FontWeights.SemiBold;
        deviceText.TextWrapping = TextWrapping.Wrap;
        deviceStatusPill = new Border
        {
            Background = SubtleFill,
            BorderBrush = SoftLine,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 5, 9, 5),
            Margin = new Thickness(0, 0, 0, 7),
            Child = deviceText
        };
        panel.Children.Add(deviceStatusPill);

        devicePicker = new ComboBox
        {
            Style = (Style)Theme["ModernComboBoxStyle"],
            ItemContainerStyle = (Style)Theme["ModernComboBoxItemStyle"],
            MinHeight = 34,
            MaxDropDownHeight = 250,
            IsTextSearchEnabled = true
        };
        AutomationProperties.SetName(devicePicker, "目标设备");
        devicePicker.SelectionChanged += delegate
        {
            if (updatingPicker) return;
            rebootSerial = null;
            int index = devicePicker.SelectedIndex;
            selectedKey = index >= 0 && index < devices.Length ? devices[index].Key : null;
            autoSelected = false;
            if (selectedKey != null) lostSelection = false;
            UpdateControls();
        };
        panel.Children.Add(devicePicker);

        probeWarning = Text("", 11.5, Amber);
        probeWarning.TextWrapping = TextWrapping.Wrap;
        probeWarning.TextTrimming = TextTrimming.CharacterEllipsis;
        probeWarning.MaxHeight = 34;
        probeWarningCard = new Border
        {
            Background = AmberTint,
            BorderBrush = AmberBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 7, 0, 0),
            Visibility = Visibility.Collapsed,
            Child = probeWarning
        };
        panel.Children.Add(probeWarningCard);

        var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        detectConnection = MakeButton("检测连接", "\uE72C");
        detectConnection.MinHeight = 32;
        detectConnection.Padding = new Thickness(10, 4, 10, 4);
        detectConnection.Margin = new Thickness(0, 0, 6, 2);
        detectConnection.Click += delegate { StartProbe(true); };
        actions.Children.Add(detectConnection);

        setupAdb = MakeButton("初始化 ADB", "\uE8D7");
        setupAdb.MinHeight = 32;
        setupAdb.Padding = new Thickness(10, 4, 10, 4);
        setupAdb.Margin = new Thickness(0, 0, 0, 2);
        setupAdb.Click += delegate { InitializeAdb(); };
        actions.Children.Add(setupAdb);
        panel.Children.Add(actions);
        return panel;
    }

    private Grid BuildLog()
    {
        var panel = new Grid();
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition());

        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        copyLog = MakeButton("复制", "\uE8C8");
        copyLog.MinHeight = 28;
        copyLog.Padding = new Thickness(9, 3, 9, 3);
        copyLog.IsEnabled = false;
        copyLog.Click += delegate
        {
            string text = logBox.SelectionLength == 0 ? logBox.Text : logBox.SelectedText;
            if (text.Length == 0) return;
            try { Clipboard.SetText(text); }
            catch (System.Runtime.InteropServices.ExternalException ex) { WriteLog("无法复制日志：" + ex.Message); }
        };
        AutomationProperties.SetName(copyLog, "复制选中的日志或全部日志");
        DockPanel.SetDock(copyLog, Dock.Right);
        bar.Children.Add(copyLog);

        var titleGroup = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleGroup.Children.Add(SectionHeading("实时日志", "\uE756"));
        var dots = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 1, 0, 0) };
        dots.Children.Add(ConsoleDot(0xFB7185));
        dots.Children.Add(ConsoleDot(0xFBBF24));
        dots.Children.Add(ConsoleDot(0x34D399));
        titleGroup.Children.Add(dots);
        bar.Children.Add(titleGroup);
        panel.Children.Add(bar);

        var consoleFrame = new Border
        {
            Background = Paint(0x0F172A),
            BorderBrush = Paint(0x1E293B),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(2)
        };

        logBox = new TextBox
        {
            Style = (Style)Theme["TerminalLogBoxStyle"],
            IsReadOnly = true,
            IsUndoEnabled = false,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
            FontSize = 12,
            Padding = new Thickness(9, 5, 9, 5),
            VerticalContentAlignment = VerticalAlignment.Top
        };
        AutomationProperties.SetName(logBox, "实时日志");
        consoleFrame.Child = logBox;
        Grid.SetRow(consoleFrame, 1);
        panel.Children.Add(consoleFrame);
        return panel;
    }

    private void ShowPage(int page)
    {
        for (int i = 0; i < pages.Length; i++)
        {
            bool active = i == page;
            pages[i].Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            navigation[i].Tag = active ? "Active" : null;
        }
        mainScroll.ScrollToTop();
    }

    private void SetSource(bool usePayload)
    {
        payloadSource = usePayload;
        folderFields.Visibility = usePayload ? Visibility.Collapsed : Visibility.Visible;
        payloadFields.Visibility = usePayload ? Visibility.Visible : Visibility.Collapsed;
        SetButtonLabel(preflightButton, usePayload ? "解包并预检" : "预检", "\uE9D9");
        InvalidatePlan();
    }

    private void InvalidatePlan()
    {
        plan = null;
        planText.Text = "尚无有效清单";
        planList.ItemsSource = null;
        planList.Visibility = Visibility.Collapsed;
        UpdateControls();
    }

    private void ShowPlan(FlashPlan value)
    {
        var rows = new List<PlanRow>();
        foreach (FlashImage image in value.Images) rows.Add(new PlanRow(image.Part, image.Group, image.Path));
        if (value.ExcludedImages != null)
        {
            foreach (string excluded in value.ExcludedImages)
            {
                string path = System.IO.Path.IsPathRooted(excluded) ? excluded : System.IO.Path.Combine(value.Directory, excluded);
                rows.Add(new PlanRow(System.IO.Path.GetFileNameWithoutExtension(excluded), "已排除", path));
            }
        }
        plan = value;
        planText.Text = PlanSummary(value);
        planList.ItemsSource = rows;
        planList.Visibility = Visibility.Visible;
    }

    private void UpdateFlashModeHint()
    {
        if (flashModeHint == null) return;
        flashModeHint.Text = allFastbootdFlashMode.IsChecked == true
            ? "先进入 fastbootd，再在其中设置活动槽、刷入全部分区、清除数据并重启。"
            : "引导阶段在 Bootloader Fastboot 刷入，其余步骤在 fastbootd 执行。";
    }

    private static string PlanSummary(FlashPlan value)
    {
        string[] groups = { "引导阶段", "必需", "可选", "杂项" };
        string summary = string.Join(" · ", groups.Select(group => group + " " + value.Images.Count(image => image.Group == group)));
        int excluded = value.ExcludedImages == null ? 0 : value.ExcludedImages.Count;
        return "拟刷入 " + value.Images.Count + " 项（" + summary + "）" + (excluded > 0 ? "；已排除的镜像 " + excluded + " 项" : "");
    }

    private void Preflight()
    {
        if (working || !preflightButton.IsEnabled) return;
        string directory = Input(payloadSource ? flashOutputPath : folderPath);
        string payload = payloadSource ? Input(flashPayloadPath) : null;
        FlashPlan result = null;
        InvalidatePlan();
        RunOperation(payload == null ? "预检" : "解包并预检", null, delegate
        {
            if (payload != null) operations.Unpack(payload, directory, WriteLog);
            result = operations.ReadImagePlan(directory);
        }, delegate
        {
            ShowPlan(result);
            return "预检完成：" + PlanSummary(result);
        });
    }

    private void Unpack()
    {
        if (working || !unpackButton.IsEnabled) return;
        string payload = Input(unpackPayloadPath);
        string directory = Input(unpackOutputPath);
        RunOperation("解包", null, delegate { operations.Unpack(payload, directory, WriteLog); },
            delegate { return "解包完成：" + directory; });
    }

    private void InitializeAdb()
    {
        if (!setupAdb.IsEnabled || session == null || !session.NeedsAdbSetup) return;
        if (!Confirm("初始化 ADB？", "ADB 会在当前 Windows 用户的 .android 目录保存 ADB 授权密钥。这不是程序的配置文件。\n如不继续，不会写入密钥；USB 调试仍需在手机上授权。", "允许初始化", false)) return;
        RunOperation("允许初始化 ADB", null, session.AllowAdbSetup, delegate
        {
            deviceFresh = false;
            return "已允许本次运行初始化 ADB，正在重新探测；USB 调试仍需在手机上授权。";
        });
    }

    private void StartFlash(bool wipe)
    {
        DeviceStatus target = CurrentTarget();
        FlashPlan checkedPlan = plan;
        if (working || confirming || !deviceFresh || !IsBootloader(target) || checkedPlan == null) return;
        bool allInFastbootd = allFastbootdFlashMode.IsChecked == true;
        string title = wipe ? "清除数据刷入" : "保留数据刷入";
        string mode = allInFastbootd ? "全部在 fastbootd" : "标准（引导阶段在 Bootloader Fastboot）";
        string parts = string.Join("、", checkedPlan.Images.Take(8).Select(image => image.Part));
        if (checkedPlan.Images.Count > 8) parts += " 等 " + checkedPlan.Images.Count + " 个分区";
        string detail = "设备：" + Describe(target) + "\n刷写模式：" + mode + "\n镜像目录：" + checkedPlan.Directory + "\n" +
            PlanSummary(checkedPlan) + "\n分区：" + parts + "\n\n" +
            (wipe ? "此模式会清除设备数据。请确认备份和机型匹配。" : "此模式不主动清除数据，但不保证数据完整。请确认备份和机型匹配。");
        if (!Confirm(title + "？", detail, "继续", wipe)) return;
        if (wipe && !Confirm("再次确认清除数据", "设备：" + Describe(target) + "\n\n设备数据将被清除，且无法通过本工具恢复。",
            "清除并刷入", true)) return;
        if (!object.ReferenceEquals(plan, checkedPlan)) return;
        RunOperation(title + " → " + Describe(target) + (allInFastbootd ? " · 全部在 fastbootd" : ""), target,
            delegate { operations.Flash(target, checkedPlan, wipe, allInFastbootd, WriteLog); },
            delegate { return "刷入流程已完成；未验证设备是否开机。"; });
    }

    private void StartCustomFlash()
    {
        DeviceStatus target = CurrentTarget();
        if (!customFlashButton.IsEnabled || !IsFastboot(target)) return;
        FlashImage image;
        try { image = FlashOperations.ReadCustomImage(customPartition.Text, Input(customImagePath)); }
        catch (Exception ex)
        {
            WriteLog("无法刷入自定义镜像：" + ex.Message);
            SetActivity("镜像输入无效，见日志", Red, RedTint);
            return;
        }

        string detail = "设备：" + Describe(target) + "\n目标分区：" + image.Part + "\n镜像文件：" + image.Path +
            "\n\n此操作会覆盖目标分区。分区或镜像不匹配可能造成数据丢失或无法启动。";
        if (!Confirm("确认刷入自定义镜像", detail, "刷入镜像", true)) return;
        RunOperation("刷入自定义镜像 → " + Describe(target) + " · " + image.Part + " · " + image.Path, target,
            delegate { operations.FlashCustomImage(target, image.Part, image.Path, WriteLog); },
            delegate { return "已刷入 " + image.Part + "；未发送重启命令。"; });
    }

    private void StartReboot(bool adb, string label, string destination)
    {
        DeviceStatus target = CurrentTarget();
        if (working || confirming || !deviceFresh || !(adb ? IsAdb(target) : IsFastboot(target))) return;
        if (!Confirm("确认重启", "设备：" + Describe(target) + "\n操作：" + label, "发送重启请求", false)) return;
        RunOperation(label + " → " + Describe(target), target,
            delegate { operations.Reboot(target, destination, WriteLog); },
            delegate
            {
                rebootMode = destination == "bootloader" ? ConnectionMode.Fastboot :
                    destination == "fastbootd" ? ConnectionMode.Fastbootd : ConnectionMode.Adb;
                rebootSerial = target.Serial;
                rebootFollowDeadline = Stopwatch.GetTimestamp() + RebootFollowSeconds * Stopwatch.Frequency;
                rebootAwaitingSameModeDeparture = target.Mode == rebootMode;
                selectedKey = null;
                autoSelected = false;
                lostSelection = true;
                return "重启请求已发送；未验证设备是否开机。";
            });
    }

    private async void RunOperation(string title, DeviceStatus expectedTarget, Action work, Func<string> complete)
    {
        if (working || confirming || closingAfterProbe) return;
        working = true;
        UpdateControls();
        SetActivity("处理中", BlueDark, BlueTint);
        try
        {
            Task previousProbe = probe;
            if (previousProbe != null) await previousProbe;
            if (expectedTarget != null)
            {
                DeviceStatus current = CurrentTarget();
                if (!deviceFresh || current == null || current.Key != expectedTarget.Key || current.Mode != expectedTarget.Mode)
                    throw new InvalidOperationException("目标已断开、切换模式或探测失败，请重新确认目标。");
            }
            WriteLog("开始：" + title);
            await Task.Run(work);
            WriteLog(complete());
            SetActivity("已完成", Green, GreenTint);
        }
        catch (Exception ex)
        {
            WriteLog("失败：" + title + " · " + ex.Message);
            SetActivity("操作失败，见日志", Red, RedTint);
        }
        finally
        {
            if (expectedTarget != null) deviceFresh = false;
            working = false;
            UpdateControls();
            StartProbe();
        }
    }

    private void StartProbe(bool manual = false)
    {
        if (closed || working || confirming || closingAfterProbe || probing) return;
        probe = ProbeDevices(manual);
    }

    private async Task ProbeDevices(bool manual)
    {
        probing = true;
        if (manual) deviceFresh = false;
        UpdateControls();
        try
        {
            DeviceSnapshot snapshot = await Task.Run(() => operations.GetDevices());
            if (closed) return;
            ApplyDevices(snapshot);
            SetProbeIssue(snapshot.Warning);
            deviceFresh = true;
            if (manual) WriteLog("检测连接：ADB：" + ProbeSummary(snapshot, true) + "；Fastboot：" + ProbeSummary(snapshot, false));
        }
        catch (Exception ex)
        {
            if (closed) return;
            SetProbeIssue("设备探测失败：" + ex.Message);
            deviceFresh = false;
        }
        finally
        {
            probing = false;
            if (!closed) UpdateControls();
        }
    }

    private string ProbeSummary(DeviceSnapshot snapshot, bool adb)
    {
        if (adb && snapshot.AdbUsbOpenFailed) return "USB 接口无法打开";
        if (!string.IsNullOrEmpty(adb ? snapshot.AdbWarning : snapshot.FastbootWarning))
            return adb && session != null && session.NeedsAdbSetup ? "未初始化" : "检测失败";
        string transport = adb ? "adb" : "fastboot";
        string[] found = snapshot.Devices.Where(device => device.Transport == transport).Select(Describe).ToArray();
        return found.Length == 0 ? "未连接" : string.Join("、", found);
    }

    private void ApplyDevices(DeviceSnapshot snapshot)
    {
        adbUsbOpenFailed = snapshot.AdbUsbOpenFailed;
        DeviceStatus[] next = (snapshot.Devices ?? new DeviceStatus[0]).OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
        bool same = devices.Length == next.Length;
        for (int i = 0; same && i < devices.Length; i++)
            same = devices[i].Key == next[i].Key && devices[i].Mode == next[i].Mode;
        devices = next;
        int selectedIndex = selectedKey == null ? -1 : Array.FindIndex(devices, item => item.Key == selectedKey);
        if (selectedKey != null && selectedIndex < 0)
        {
            selectedKey = null;
            autoSelected = false;
            lostSelection = true;
        }
        if (autoSelected && devices.Length > 1)
        {
            selectedIndex = -1;
            selectedKey = null;
            autoSelected = false;
        }
        if (firstNonemptySnapshot && devices.Length > 0)
        {
            firstNonemptySnapshot = false;
            if (devices.Length == 1)
            {
                selectedIndex = 0;
                selectedKey = devices[0].Key;
                autoSelected = true;
            }
        }
        selectedIndex = FollowRebootSelection(selectedIndex);
        updatingPicker = true;
        try
        {
            if (!same) devicePicker.ItemsSource = devices.Select(Describe).ToArray();
            if (devicePicker.SelectedIndex != selectedIndex) devicePicker.SelectedIndex = selectedIndex;
        }
        finally { updatingPicker = false; }
    }

    private int FollowRebootSelection(int selectedIndex)
    {
        if (rebootSerial == null) return selectedIndex;
        if (Stopwatch.GetTimestamp() >= rebootFollowDeadline)
        {
            rebootSerial = null;
            return selectedIndex;
        }

        int match = Array.FindIndex(devices, item => item.Serial == rebootSerial && item.Mode == rebootMode);
        if (match >= 0 && devices.Count(item => item.Serial == rebootSerial) == 1)
        {
            selectedKey = devices[match].Key;
            lostSelection = false;
            // 模式不变时，第一份快照可能仍是旧连接；继续观察短暂断线后的重连。
            if (!rebootAwaitingSameModeDeparture) rebootSerial = null;
            return match;
        }

        rebootAwaitingSameModeDeparture = false;
        selectedKey = null;
        lostSelection = true;
        return -1;
    }

    private void SetProbeIssue(string warning)
    {
        warning = (warning ?? "").Trim();
        if (string.Equals(probeIssue, warning, StringComparison.Ordinal)) return;
        probeIssue = warning;
        probeWarning.Text = warning.Length == 0 ? "" : "探测警告：" + warning;
        probeWarning.ToolTip = warning.Length == 0 ? null : warning;
        Visibility vis = warning.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        probeWarning.Visibility = vis;
        if (probeWarningCard != null) probeWarningCard.Visibility = vis;
        if (warning.Length > 0) WriteLog("探测警告：" + warning);
    }

    private void UpdateControls()
    {
        if (devicePicker == null) return;
        DeviceStatus target = CurrentTarget();
        bool available = !working && !confirming && !closingAfterProbe;
        bool needsAdbSetup = session != null && session.NeedsAdbSetup;
        setupAdb.Visibility = needsAdbSetup ? Visibility.Visible : Visibility.Collapsed;
        setupAdb.IsEnabled = available && needsAdbSetup;
        detectConnection.IsEnabled = available && !probing;
        devicePicker.IsEnabled = available && deviceFresh && devices.Length > 0;
        devicePicker.ToolTip = target == null ? null : Describe(target);
        preflightButton.IsEnabled = available && (payloadSource
            ? Input(flashPayloadPath).Length > 0 && Input(flashOutputPath).Length > 0
            : Input(folderPath).Length > 0);
        unpackButton.IsEnabled = available && Input(unpackPayloadPath).Length > 0 && Input(unpackOutputPath).Length > 0;
        // 忙时锁定输入，日志和导航仍可操作。
        pages[0].IsEnabled = pages[1].IsEnabled = pages[3].IsEnabled = available;
        bool bootloaderReady = deviceFresh && IsBootloader(target);
        bool customFastbootReady = deviceFresh && IsFastboot(target);
        keepButton.IsEnabled = wipeButton.IsEnabled = available && bootloaderReady && plan != null;
        customFlashButton.IsEnabled = available && customFastbootReady && !string.IsNullOrWhiteSpace(customPartition.Text) &&
            Input(customImagePath).Length > 0;
        customTargetText.Text = customFastbootReady ? "目标：" + Describe(target) : "未选择 Fastboot / fastbootd 设备";
        StyleBanner(customTargetBanner, customTargetText, customFastbootReady);

        foreach (KeyValuePair<Button, bool> option in rebootButtons)
            option.Key.IsEnabled = available && deviceFresh && (option.Value ? IsAdb(target) : IsFastboot(target));

        if (!deviceFresh)
        {
            deviceText.Text = working ? "操作期间暂停探测" : probing || string.IsNullOrEmpty(probeIssue) ? "正在探测…" : "当前状态无法确认";
            SetDevicePillVisual(Muted, SubtleFill, SoftLine);
        }
        else if (target != null)
        {
            deviceText.Text = "●  " + DeviceMode(target);
            bool healthy = IsAdb(target) || IsFastboot(target);
            SetDevicePillVisual(healthy ? Green : Amber, healthy ? GreenTint : AmberTint, healthy ? GreenBorder : AmberBorder);
        }
        else if (devices.Length == 0 && adbUsbOpenFailed)
        {
            deviceText.Text = "ADB 无法打开 USB 接口";
            SetDevicePillVisual(Amber, AmberTint, AmberBorder);
        }
        else if (rebootSerial != null)
        {
            deviceText.Text = "等待原设备重新连接…";
            SetDevicePillVisual(BlueDark, BlueTint, BlueBorder);
        }
        else
        {
            deviceText.Text = devices.Length == 0 ? (string.IsNullOrEmpty(probeIssue) ? "未连接" : "未检测到设备") :
                lostSelection ? "原目标已断开，请重新选择" : "请选择目标设备";
            bool warn = lostSelection && devices.Length > 0;
            SetDevicePillVisual(warn ? Amber : Muted, warn ? AmberTint : SubtleFill, warn ? AmberBorder : SoftLine);
        }

        bool rebootReady = target != null && deviceFresh && (IsAdb(target) || IsFastboot(target));
        rebootText.Text = target != null && deviceFresh ? "目标：" + Describe(target) : "未选择可见设备";
        StyleBanner(rebootTargetBanner, rebootText, rebootReady);
    }

    private void SetDevicePillVisual(Brush fg, Brush bg, Brush border)
    {
        deviceText.Foreground = fg;
        if (deviceStatusPill != null)
        {
            deviceStatusPill.Background = bg;
            deviceStatusPill.BorderBrush = border;
        }
    }

    private static void StyleBanner(Border banner, TextBlock label, bool active)
    {
        if (banner == null) return;
        banner.Background = active ? GreenTint : SubtleFill;
        banner.BorderBrush = active ? GreenBorder : Line;
        label.Foreground = active ? Green : Muted;
    }

    private DeviceStatus CurrentTarget()
    {
        return selectedKey == null ? null : Array.Find(devices, item => item.Key == selectedKey);
    }

    private static string DeviceMode(DeviceStatus target)
    {
        switch (target.Mode)
        {
            case ConnectionMode.AdbUnauthorized: return "ADB 未授权";
            case ConnectionMode.AdbOffline: return "ADB 离线";
            case ConnectionMode.FastbootUnknown: return "Fastboot 未知";
            default: return target.ModeLabel;
        }
    }

    private static string Describe(DeviceStatus target) { return target.Serial + " · " + DeviceMode(target); }
    private static bool IsAdb(DeviceStatus target) { return target != null && target.Mode == ConnectionMode.Adb; }
    private static bool IsBootloader(DeviceStatus target) { return target != null && target.Mode == ConnectionMode.Fastboot; }
    private static bool IsFastboot(DeviceStatus target)
    {
        return target != null && (target.Mode == ConnectionMode.Fastboot || target.Mode == ConnectionMode.Fastbootd);
    }

    private bool Confirm(string title, string details, string action, bool danger)
    {
        confirming = true;
        try
        {
            var dialog = new Window
            {
                Title = title, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
                Width = 530, SizeToContent = SizeToContent.Height, MaxHeight = 480,
                FontFamily = FontFamily, FontSize = FontSize, Background = SurfaceFill, Foreground = Ink,
                UseLayoutRounding = true, SnapsToDevicePixels = true
            };
            dialog.Resources.MergedDictionaries.Add(Theme);

            // 注意：保持 dialog.Content 为 DockPanel 且 Children[0] 为底部按钮 StackPanel（[0]=取消，[1]=确认），以严格兼容自动化测试契约。
            var layout = new DockPanel { Margin = new Thickness(22, 20, 22, 18) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            Button cancel = MakeButton("取消", null);
            cancel.MinWidth = 84;
            cancel.IsCancel = true;
            cancel.IsDefault = true;
            actions.Children.Add(cancel);

            Button accept = MakeButton(action, null);
            accept.MinWidth = 98;
            accept.Margin = new Thickness(10, 0, 0, 0);
            if (danger) accept.Style = (Style)Theme["DangerSolidButtonStyle"];
            else SetMainButton(accept, true);
            accept.Click += delegate { dialog.DialogResult = true; };
            actions.Children.Add(accept);
            DockPanel.SetDock(actions, Dock.Bottom);
            layout.Children.Add(actions);

            var bodyStack = new StackPanel { Margin = new Thickness(0, 0, 0, 18) };
            var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
            var badge = new Border
            {
                Width = 34, Height = 34, CornerRadius = new CornerRadius(9),
                Background = danger ? RedTint : BlueTint,
                BorderBrush = danger ? RedBorder : BlueBorder,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 10, 0),
                Child = BuildIcon(danger ? "\uE7BA" : "\uE946", 16, danger ? Red : BlueDark)
            };
            ((TextBlock)badge.Child).HorizontalAlignment = HorizontalAlignment.Center;
            headerRow.Children.Add(badge);
            var heading = Heading(title, 16);
            heading.VerticalAlignment = VerticalAlignment.Center;
            headerRow.Children.Add(heading);
            bodyStack.Children.Add(headerRow);

            TextBlock message = Text(details, 13, SecondaryInk);
            message.LineHeight = 20;
            message.TextWrapping = TextWrapping.Wrap;
            var detailBox = new Border
            {
                Background = SubtleFill,
                BorderBrush = Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(13, 11, 13, 11),
                Child = new ScrollViewer
                {
                    Content = message, MaxHeight = 290,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
                }
            };
            bodyStack.Children.Add(detailBox);
            layout.Children.Add(bodyStack);

            dialog.Content = layout;
            dialog.Loaded += delegate { cancel.Focus(); };
            return dialog.ShowDialog() == true;
        }
        finally
        {
            confirming = false;
            UpdateControls();
        }
    }

    private void SetActivity(string text, Brush foreground, Brush background)
    {
        activityText.Text = text;
        activityText.Foreground = foreground;
        activityBadge.Background = background;
        activityBadge.BorderBrush = foreground == BlueDark ? BlueBorder :
            foreground == Green ? GreenBorder :
            foreground == Red ? RedBorder : Line;
        if (activityDot != null)
        {
            activityDot.Fill = foreground;
            if (text == "处理中")
            {
                var pulse = new DoubleAnimation(1.0, 0.3, TimeSpan.FromMilliseconds(650))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever
                };
                activityDot.BeginAnimation(UIElement.OpacityProperty, pulse);
            }
            else
            {
                activityDot.BeginAnimation(UIElement.OpacityProperty, null);
                activityDot.Opacity = 1.0;
            }
        }
    }

    private void WriteLog(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        lock (logGate)
        {
            pendingLog.Append(DateTime.Now.ToString("HH:mm:ss")).Append("  ").AppendLine(message.TrimEnd());
            if (pendingLog.Length > LogLimit) pendingLog.Remove(0, pendingLog.Length - LogLimit);
            if (logPosted || Dispatcher.HasShutdownStarted) return;
            logPosted = true;
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(FlushLog));
    }

    private void FlushLog()
    {
        string text;
        lock (logGate)
        {
            text = pendingLog.ToString();
            pendingLog.Clear();
            logPosted = false;
        }
        if (closed) return;
        string previous = logBox.Text;
        bool follow = logBox.SelectionLength == 0 && logBox.CaretIndex == previous.Length;
        if (previous.Length + text.Length > LogLimit)
        {
            string combined = previous + text;
            int first = combined.IndexOf('\n', combined.Length - LogLimit);
            logBox.Text = combined.Substring(first < 0 ? combined.Length - LogLimit : first + 1);
        }
        else logBox.AppendText(text);
        if (follow)
        {
            logBox.CaretIndex = logBox.Text.Length;
            logBox.ScrollToEnd();
        }
        copyLog.IsEnabled = logBox.Text.Length > 0;
    }

    private FrameworkElement PathField(string label, bool file, bool allowCreate, out TextBox input, string fileFilter = "BIN 文件 (*.bin)|*.bin")
    {
        var group = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 12) };
        var caption = Text(label, 12, SecondaryInk);
        caption.FontWeight = FontWeights.Medium;
        caption.Margin = new Thickness(0, 0, 0, 5);
        DockPanel.SetDock(caption, Dock.Top);
        group.Children.Add(caption);
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var box = new TextBox
        {
            Style = (Style)Theme["ModernTextBoxStyle"],
            MinWidth = 0,
            MinHeight = 38,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        input = box;
        AutomationProperties.SetLabeledBy(box, caption);
        row.Children.Add(box);
        Button browse = MakeButton("浏览…", "\uE8B7");
        browse.MinHeight = 38;
        AutomationProperties.SetName(browse, "浏览" + label);
        browse.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(browse, 1);
        browse.Click += delegate { Browse(box, label, file, allowCreate, fileFilter); };
        row.Children.Add(browse);
        group.Children.Add(row);
        return group;
    }

    private void Browse(TextBox box, string label, bool file, bool allowCreate, string fileFilter)
    {
        try
        {
            if (file)
            {
                var picker = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择" + label, Filter = fileFilter, CheckFileExists = true,
                    Multiselect = false, FileName = Input(box)
                };
                if (picker.ShowDialog(this) == true) box.Text = picker.FileName;
            }
            else
            {
                using (var picker = new Forms.FolderBrowserDialog())
                {
                    picker.Description = "选择" + label;
                    picker.ShowNewFolderButton = allowCreate;
                    picker.SelectedPath = Input(box);
                    if (picker.ShowDialog(new FolderOwner(new WindowInteropHelper(this).Handle)) == Forms.DialogResult.OK)
                        box.Text = picker.SelectedPath;
                }
            }
        }
        catch (Exception ex)
        {
            WriteLog("无法打开路径选择器：" + ex.Message);
            SetActivity("路径选择失败，见日志", Red, RedTint);
        }
    }

    private static string Input(TextBox box) { return box.Text.Trim(); }

    private static StackPanel Page(string title, string subtitle)
    {
        var panel = new StackPanel { Margin = new Thickness(18, 16, 18, 18) };
        TextBlock name = Heading(title, 21);
        panel.Children.Add(name);
        if (!string.IsNullOrEmpty(subtitle))
        {
            TextBlock desc = Text(subtitle, 12, Muted);
            desc.TextWrapping = TextWrapping.Wrap;
            desc.Margin = new Thickness(0, 4, 0, 13);
            panel.Children.Add(desc);
        }
        return panel;
    }

    private static Border SubCard()
    {
        return new Border
        {
            Background = SubtleFill,
            BorderBrush = SoftLine,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(13, 12, 13, 12)
        };
    }

    private static Border MakeTargetBanner(string glyph, TextBlock label)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var icon = BuildIcon(glyph, 14, BlueDark);
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 2, 8, 0);
        row.Children.Add(icon);
        Grid.SetColumn(label, 1);
        row.Children.Add(label);
        return new Border
        {
            Background = SubtleFill,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(13, 9, 13, 9),
            Margin = new Thickness(0, 0, 0, 14),
            Child = row
        };
    }

    private static StackPanel SectionHeading(string title, string glyph)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var badge = new Border
        {
            Width = 24, Height = 24, CornerRadius = new CornerRadius(6),
            Background = BlueTint, Margin = new Thickness(0, 0, 8, 0),
            Child = BuildIcon(glyph, 12, BlueDark)
        };
        ((TextBlock)badge.Child).HorizontalAlignment = HorizontalAlignment.Center;
        row.Children.Add(badge);
        var text = Heading(title, 13.5);
        text.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(text);
        return row;
    }

    private static Ellipse ConsoleDot(int rgb)
    {
        return new Ellipse { Width = 8, Height = 8, Fill = Paint(rgb), Margin = new Thickness(0, 0, 5, 0) };
    }

    private static void AddNote(Panel panel, string note, Brush color)
    {
        bool isWarning = color == Amber;
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var icon = BuildIcon(isWarning ? "\uE7BA" : "\uE946", 13, color);
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 2, 8, 0);
        row.Children.Add(icon);
        var text = Text(note, 12, color);
        text.TextWrapping = TextWrapping.Wrap;
        text.LineHeight = 18;
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        panel.Children.Add(new Border
        {
            Background = isWarning ? AmberTint : SurfaceFill,
            BorderBrush = isWarning ? AmberBorder : Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(11, 8, 11, 8),
            Margin = new Thickness(0, 4, 0, 0),
            Child = row
        });
    }

    private static Border Surface(UIElement content, Thickness padding)
    {
        return new Border
        {
            Background = SurfaceFill,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = padding,
            Effect = SoftShadow(0x0F172A, 18, 3, 0.045),
            Child = content
        };
    }

    private static TextBlock Text(string text, double size, Brush color)
    {
        return new TextBlock { Text = text, FontSize = size, Foreground = color };
    }

    private static TextBlock Heading(string text, double size)
    {
        var block = Text(text, size, Ink);
        block.FontWeight = FontWeights.SemiBold;
        return block;
    }

    private static TextBlock BuildIcon(string glyph, double size, Brush color)
    {
        return new TextBlock
        {
            Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets, Segoe UI Symbol"), FontSize = size,
            Foreground = color, VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static Button MakeNavButton(string label, string glyph)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var icon = BuildIcon(glyph, 14, null);
        icon.ClearValue(TextBlock.ForegroundProperty);
        icon.Margin = new Thickness(0, 0, 10, 0);
        row.Children.Add(icon);
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, FontSize = 13.5 };
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        var button = new Button
        {
            Style = (Style)Theme["NavButtonStyle"],
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 5),
            MinHeight = 40,
            Content = row
        };
        AutomationProperties.SetName(button, label);
        return button;
    }

    private static Button MakeButton(string label, string glyph)
    {
        var button = new Button
        {
            Style = (Style)Theme["SecondaryButtonStyle"],
            Padding = new Thickness(13, 6, 13, 6),
            MinHeight = 36
        };
        SetButtonLabel(button, label, glyph);
        return button;
    }

    private static void SetButtonLabel(Button button, string label, string glyph)
    {
        AutomationProperties.SetName(button, label);
        if (glyph == null) { button.Content = label; return; }
        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var icon = BuildIcon(glyph, 13, null);
        icon.ClearValue(TextBlock.ForegroundProperty);
        icon.Margin = new Thickness(0, 0, 6, 0);
        content.Children.Add(icon);
        content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        button.Content = content;
    }

    private static void SetMainButton(Button button, bool includeBorder)
    {
        button.Style = (Style)Theme["PrimaryButtonStyle"];
    }

    private static DropShadowEffect SoftShadow(int rgb, double blur, double depth, double opacity)
    {
        var shadow = new DropShadowEffect
        {
            Color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb),
            BlurRadius = blur,
            ShadowDepth = depth,
            Direction = 270,
            Opacity = opacity
        };
        shadow.Freeze();
        return shadow;
    }

    private static Brush MakeLinearGradient(int startRgb, int endRgb, bool diagonal)
    {
        var brush = new LinearGradientBrush(
            Color.FromRgb((byte)(startRgb >> 16), (byte)(startRgb >> 8), (byte)startRgb),
            Color.FromRgb((byte)(endRgb >> 16), (byte)(endRgb >> 8), (byte)endRgb),
            new Point(0, 0),
            diagonal ? new Point(1, 1) : new Point(0, 1));
        brush.Freeze();
        return brush;
    }

    private static Brush Paint(int rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    private static ResourceDictionary LoadTheme()
    {
        const string xaml = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>

    <!-- Uiverse Primary Elevated Gradient Button -->
    <Style x:Key='PrimaryButtonStyle' TargetType='Button'>
        <Setter Property='Foreground' Value='#FFFFFF'/>
        <Setter Property='FontWeight' Value='SemiBold'/>
        <Setter Property='Padding' Value='16,7'/>
        <Setter Property='MinHeight' Value='36'/>
        <Setter Property='Cursor' Value='Hand'/>
        <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='Button'>
                    <Border x:Name='root' CornerRadius='9' BorderThickness='1' BorderBrush='#1D4ED8' Padding='{TemplateBinding Padding}' RenderTransformOrigin='0.5,0.5'>
                        <Border.Background>
                            <LinearGradientBrush StartPoint='0,0' EndPoint='0,1'>
                                <GradientStop Color='#3B82F6' Offset='0'/>
                                <GradientStop Color='#1D4ED8' Offset='1'/>
                            </LinearGradientBrush>
                        </Border.Background>
                        <Border.Effect>
                            <DropShadowEffect Color='#2563EB' BlurRadius='12' ShadowDepth='2' Direction='270' Opacity='0.26'/>
                        </Border.Effect>
                        <ContentPresenter HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalAlignment='Center'/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter TargetName='root' Property='BorderBrush' Value='#2563EB'/>
                            <Setter TargetName='root' Property='Background'>
                                <Setter.Value>
                                    <LinearGradientBrush StartPoint='0,0' EndPoint='0,1'>
                                        <GradientStop Color='#60A5FA' Offset='0'/>
                                        <GradientStop Color='#2563EB' Offset='1'/>
                                    </LinearGradientBrush>
                                </Setter.Value>
                            </Setter>
                        </Trigger>
                        <Trigger Property='IsKeyboardFocused' Value='True'>
                            <Setter TargetName='root' Property='BorderBrush' Value='#93C5FD'/>
                        </Trigger>
                        <Trigger Property='IsPressed' Value='True'>
                            <Setter TargetName='root' Property='RenderTransform'>
                                <Setter.Value><TranslateTransform Y='1'/></Setter.Value>
                            </Setter>
                            <Setter TargetName='root' Property='Background' Value='#1E40AF'/>
                        </Trigger>
                        <Trigger Property='IsEnabled' Value='False'>
                            <Setter TargetName='root' Property='Background' Value='#E2E8F0'/>
                            <Setter TargetName='root' Property='BorderBrush' Value='#CBD5E1'/>
                            <Setter TargetName='root' Property='Effect' Value='{x:Null}'/>
                            <Setter Property='Foreground' Value='#94A3B8'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Uiverse Secondary Tactile Card Button -->
    <Style x:Key='SecondaryButtonStyle' TargetType='Button'>
        <Setter Property='Foreground' Value='#1E293B'/>
        <Setter Property='FontWeight' Value='Medium'/>
        <Setter Property='Padding' Value='13,6'/>
        <Setter Property='MinHeight' Value='36'/>
        <Setter Property='Cursor' Value='Hand'/>
        <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='Button'>
                    <Border x:Name='root' Background='#FFFFFF' BorderBrush='#CBD5E1' BorderThickness='1' CornerRadius='9' Padding='{TemplateBinding Padding}' RenderTransformOrigin='0.5,0.5'>
                        <Border.Effect>
                            <DropShadowEffect Color='#0F172A' BlurRadius='6' ShadowDepth='1' Direction='270' Opacity='0.05'/>
                        </Border.Effect>
                        <ContentPresenter HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalAlignment='Center'/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter TargetName='root' Property='Background' Value='#F8FAFF'/>
                            <Setter TargetName='root' Property='BorderBrush' Value='#60A5FA'/>
                            <Setter Property='Foreground' Value='#1D4ED8'/>
                        </Trigger>
                        <Trigger Property='IsKeyboardFocused' Value='True'>
                            <Setter TargetName='root' Property='BorderBrush' Value='#2563EB'/>
                        </Trigger>
                        <Trigger Property='IsPressed' Value='True'>
                            <Setter TargetName='root' Property='RenderTransform'>
                                <Setter.Value><TranslateTransform Y='1'/></Setter.Value>
                            </Setter>
                            <Setter TargetName='root' Property='Background' Value='#EFF6FF'/>
                        </Trigger>
                        <Trigger Property='IsEnabled' Value='False'>
                            <Setter TargetName='root' Property='Background' Value='#F8FAFC'/>
                            <Setter TargetName='root' Property='BorderBrush' Value='#E2E8F0'/>
                            <Setter TargetName='root' Property='Effect' Value='{x:Null}'/>
                            <Setter Property='Foreground' Value='#94A3B8'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Uiverse Soft Rose Danger Button -->
    <Style x:Key='DangerOutlineButtonStyle' TargetType='Button'>
        <Setter Property='Foreground' Value='#E11D48'/>
        <Setter Property='FontWeight' Value='SemiBold'/>
        <Setter Property='Padding' Value='15,7'/>
        <Setter Property='MinHeight' Value='36'/>
        <Setter Property='Cursor' Value='Hand'/>
        <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='Button'>
                    <Border x:Name='root' Background='#FFF1F2' BorderBrush='#FECDD3' BorderThickness='1' CornerRadius='9' Padding='{TemplateBinding Padding}' RenderTransformOrigin='0.5,0.5'>
                        <ContentPresenter HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalAlignment='Center'/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter TargetName='root' Property='Background' Value='#FFE4E6'/>
                            <Setter TargetName='root' Property='BorderBrush' Value='#FB7185'/>
                            <Setter Property='Foreground' Value='#BE123C'/>
                        </Trigger>
                        <Trigger Property='IsKeyboardFocused' Value='True'>
                            <Setter TargetName='root' Property='BorderBrush' Value='#E11D48'/>
                        </Trigger>
                        <Trigger Property='IsPressed' Value='True'>
                            <Setter TargetName='root' Property='RenderTransform'>
                                <Setter.Value><TranslateTransform Y='1'/></Setter.Value>
                            </Setter>
                            <Setter TargetName='root' Property='Background' Value='#FECDD3'/>
                        </Trigger>
                        <Trigger Property='IsEnabled' Value='False'>
                            <Setter TargetName='root' Property='Background' Value='#F8FAFC'/>
                            <Setter TargetName='root' Property='BorderBrush' Value='#E2E8F0'/>
                            <Setter Property='Foreground' Value='#CBD5E1'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Uiverse Solid Danger CTA Button (for destructive modal confirm) -->
    <Style x:Key='DangerSolidButtonStyle' TargetType='Button'>
        <Setter Property='Foreground' Value='#FFFFFF'/>
        <Setter Property='FontWeight' Value='SemiBold'/>
        <Setter Property='Padding' Value='16,7'/>
        <Setter Property='MinHeight' Value='36'/>
        <Setter Property='Cursor' Value='Hand'/>
        <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='Button'>
                    <Border x:Name='root' BorderBrush='#BE123C' BorderThickness='1' CornerRadius='9' Padding='{TemplateBinding Padding}' RenderTransformOrigin='0.5,0.5'>
                        <Border.Background>
                            <LinearGradientBrush StartPoint='0,0' EndPoint='0,1'>
                                <GradientStop Color='#F43F5E' Offset='0'/>
                                <GradientStop Color='#E11D48' Offset='1'/>
                            </LinearGradientBrush>
                        </Border.Background>
                        <Border.Effect>
                            <DropShadowEffect Color='#E11D48' BlurRadius='12' ShadowDepth='2' Direction='270' Opacity='0.26'/>
                        </Border.Effect>
                        <ContentPresenter HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalAlignment='Center'/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter TargetName='root' Property='Background'>
                                <Setter.Value>
                                    <LinearGradientBrush StartPoint='0,0' EndPoint='0,1'>
                                        <GradientStop Color='#FB7185' Offset='0'/>
                                        <GradientStop Color='#E11D48' Offset='1'/>
                                    </LinearGradientBrush>
                                </Setter.Value>
                            </Setter>
                        </Trigger>
                        <Trigger Property='IsKeyboardFocused' Value='True'>
                            <Setter TargetName='root' Property='BorderBrush' Value='#FDA4AF'/>
                        </Trigger>
                        <Trigger Property='IsPressed' Value='True'>
                            <Setter TargetName='root' Property='RenderTransform'>
                                <Setter.Value><TranslateTransform Y='1'/></Setter.Value>
                            </Setter>
                            <Setter TargetName='root' Property='Background' Value='#BE123C'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Uiverse Sidebar Nav Pill Button -->
    <Style x:Key='NavButtonStyle' TargetType='Button'>
        <Setter Property='Foreground' Value='#475569'/>
        <Setter Property='FontWeight' Value='Medium'/>
        <Setter Property='Padding' Value='12,8'/>
        <Setter Property='Cursor' Value='Hand'/>
        <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='Button'>
                    <Border x:Name='root' Background='Transparent' BorderBrush='Transparent' BorderThickness='1' CornerRadius='10' Padding='{TemplateBinding Padding}'>
                        <Grid>
                            <Border x:Name='bar' Width='3.5' Height='18' CornerRadius='2' Background='#2563EB' HorizontalAlignment='Left' Margin='-8,0,0,0' Visibility='Collapsed'/>
                            <ContentPresenter HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalAlignment='Center'/>
                        </Grid>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter TargetName='root' Property='Background' Value='#F1F5F9'/>
                            <Setter Property='Foreground' Value='#0F172A'/>
                        </Trigger>
                        <Trigger Property='Tag' Value='Active'>
                            <Setter TargetName='root' Property='Background'>
                                <Setter.Value>
                                    <LinearGradientBrush StartPoint='0,0' EndPoint='1,0'>
                                        <GradientStop Color='#EFF6FF' Offset='0'/>
                                        <GradientStop Color='#F5F9FF' Offset='1'/>
                                    </LinearGradientBrush>
                                </Setter.Value>
                            </Setter>
                            <Setter TargetName='root' Property='BorderBrush' Value='#BFDBFE'/>
                            <Setter TargetName='bar' Property='Visibility' Value='Visible'/>
                            <Setter Property='Foreground' Value='#1D4ED8'/>
                            <Setter Property='FontWeight' Value='SemiBold'/>
                        </Trigger>
                        <Trigger Property='IsKeyboardFocused' Value='True'>
                            <Setter TargetName='root' Property='BorderBrush' Value='#93C5FD'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Uiverse Interactive Command Tile for Reboot Page -->
    <Style x:Key='RebootCardButtonStyle' TargetType='Button'>
        <Setter Property='Foreground' Value='#0F172A'/>
        <Setter Property='Padding' Value='10,9'/>
        <Setter Property='Cursor' Value='Hand'/>
        <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='Button'>
                    <Border x:Name='root' Background='#FFFFFF' BorderBrush='#E2E8F0' BorderThickness='1' CornerRadius='10' Padding='{TemplateBinding Padding}' RenderTransformOrigin='0.5,0.5'>
                        <Border.Effect>
                            <DropShadowEffect Color='#0F172A' BlurRadius='8' ShadowDepth='1' Direction='270' Opacity='0.04'/>
                        </Border.Effect>
                        <ContentPresenter HorizontalAlignment='Stretch' VerticalAlignment='Center'/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter TargetName='root' Property='Background' Value='#F8FAFF'/>
                            <Setter TargetName='root' Property='BorderBrush' Value='#60A5FA'/>
                        </Trigger>
                        <Trigger Property='IsKeyboardFocused' Value='True'>
                            <Setter TargetName='root' Property='BorderBrush' Value='#2563EB'/>
                        </Trigger>
                        <Trigger Property='IsPressed' Value='True'>
                            <Setter TargetName='root' Property='RenderTransform'>
                                <Setter.Value><TranslateTransform Y='1'/></Setter.Value>
                            </Setter>
                            <Setter TargetName='root' Property='Background' Value='#EFF6FF'/>
                        </Trigger>
                        <Trigger Property='IsEnabled' Value='False'>
                            <Setter TargetName='root' Property='Background' Value='#F8FAFC'/>
                            <Setter TargetName='root' Property='BorderBrush' Value='#E2E8F0'/>
                            <Setter TargetName='root' Property='Effect' Value='{x:Null}'/>
                            <Setter TargetName='root' Property='Opacity' Value='0.52'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Uiverse Segmented Pill RadioButton -->
    <Style x:Key='SegmentedRadioStyle' TargetType='RadioButton'>
        <Setter Property='Foreground' Value='#64748B'/>
        <Setter Property='FontWeight' Value='Medium'/>
        <Setter Property='Cursor' Value='Hand'/>
        <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='RadioButton'>
                    <Border x:Name='pill' Background='Transparent' BorderBrush='Transparent' BorderThickness='1' CornerRadius='7' Padding='14,6'>
                        <StackPanel Orientation='Horizontal' VerticalAlignment='Center'>
                            <Ellipse x:Name='dot' Width='7' Height='7' Fill='#CBD5E1' Margin='0,0,7,0' VerticalAlignment='Center'/>
                            <ContentPresenter VerticalAlignment='Center'/>
                        </StackPanel>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter Property='Foreground' Value='#1E293B'/>
                        </Trigger>
                        <Trigger Property='IsChecked' Value='True'>
                            <Setter TargetName='pill' Property='Background' Value='#FFFFFF'/>
                            <Setter TargetName='pill' Property='BorderBrush' Value='#DBEAFE'/>
                            <Setter TargetName='pill' Property='Effect'>
                                <Setter.Value>
                                    <DropShadowEffect Color='#0F172A' BlurRadius='6' ShadowDepth='1' Direction='270' Opacity='0.07'/>
                                </Setter.Value>
                            </Setter>
                            <Setter TargetName='dot' Property='Fill' Value='#2563EB'/>
                            <Setter Property='Foreground' Value='#1D4ED8'/>
                            <Setter Property='FontWeight' Value='SemiBold'/>
                        </Trigger>
                        <Trigger Property='IsKeyboardFocused' Value='True'>
                            <Setter TargetName='pill' Property='BorderBrush' Value='#60A5FA'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Uiverse Focus-Glow TextBox -->
    <Style x:Key='ModernTextBoxStyle' TargetType='TextBox'>
        <Setter Property='Foreground' Value='#0F172A'/>
        <Setter Property='CaretBrush' Value='#2563EB'/>
        <Setter Property='SelectionBrush' Value='#93C5FD'/>
        <Setter Property='Padding' Value='10,6'/>
        <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='TextBox'>
                    <Border x:Name='box' Background='#FFFFFF' BorderBrush='#CBD5E1' BorderThickness='1' CornerRadius='9'>
                        <ScrollViewer x:Name='PART_ContentHost' Margin='2,0' VerticalAlignment='Center'/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter TargetName='box' Property='BorderBrush' Value='#94A3B8'/>
                        </Trigger>
                        <Trigger Property='IsKeyboardFocused' Value='True'>
                            <Setter TargetName='box' Property='BorderBrush' Value='#2563EB'/>
                            <Setter TargetName='box' Property='Effect'>
                                <Setter.Value>
                                    <DropShadowEffect Color='#3B82F6' BlurRadius='9' ShadowDepth='0' Opacity='0.22'/>
                                </Setter.Value>
                            </Setter>
                        </Trigger>
                        <Trigger Property='IsEnabled' Value='False'>
                            <Setter TargetName='box' Property='Background' Value='#F1F5F9'/>
                            <Setter TargetName='box' Property='BorderBrush' Value='#E2E8F0'/>
                            <Setter Property='Foreground' Value='#94A3B8'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Slim Modern ScrollBar Styles (with Line RepeatButtons, >=3:1 high-contrast thumbs & full hit targets) -->
    <Style x:Key='ScrollThumbStyle' TargetType='Thumb'>
        <Setter Property='SnapsToDevicePixels' Value='True'/>
        <Setter Property='OverridesDefaultStyle' Value='True'/>
        <Setter Property='IsTabStop' Value='False'/>
        <Setter Property='Focusable' Value='False'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='Thumb'>
                    <Grid Background='Transparent'>
                        <Border x:Name='thumbBd' Background='#64748B' CornerRadius='3.5' Margin='1.5,1'/>
                    </Grid>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter TargetName='thumbBd' Property='Background' Value='#475569'/>
                        </Trigger>
                        <Trigger Property='IsDragging' Value='True'>
                            <Setter TargetName='thumbBd' Property='Background' Value='#334155'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style x:Key='ScrollPageButtonStyle' TargetType='RepeatButton'>
        <Setter Property='OverridesDefaultStyle' Value='True'/>
        <Setter Property='IsTabStop' Value='False'/>
        <Setter Property='Focusable' Value='False'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='RepeatButton'>
                    <Border Background='Transparent'/>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style x:Key='ScrollLineButtonStyle' TargetType='RepeatButton'>
        <Setter Property='OverridesDefaultStyle' Value='True'/>
        <Setter Property='IsTabStop' Value='False'/>
        <Setter Property='Focusable' Value='False'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='RepeatButton'>
                    <Border x:Name='btnBd' Background='Transparent' CornerRadius='3'>
                        <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter TargetName='btnBd' Property='Background' Value='#E2E8F0'/>
                        </Trigger>
                        <Trigger Property='IsPressed' Value='True'>
                            <Setter TargetName='btnBd' Property='Background' Value='#CBD5E1'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style x:Key='DarkScrollLineButtonStyle' TargetType='RepeatButton'>
        <Setter Property='OverridesDefaultStyle' Value='True'/>
        <Setter Property='IsTabStop' Value='False'/>
        <Setter Property='Focusable' Value='False'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='RepeatButton'>
                    <Border x:Name='btnBd' Background='Transparent' CornerRadius='3'>
                        <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter TargetName='btnBd' Property='Background' Value='#1E293B'/>
                        </Trigger>
                        <Trigger Property='IsPressed' Value='True'>
                            <Setter TargetName='btnBd' Property='Background' Value='#334155'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style TargetType='ScrollBar'>
        <Setter Property='SnapsToDevicePixels' Value='True'/>
        <Setter Property='OverridesDefaultStyle' Value='True'/>
        <Style.Triggers>
            <Trigger Property='Orientation' Value='Vertical'>
                <Setter Property='Width' Value='10'/>
                <Setter Property='Height' Value='Auto'/>
                <Setter Property='Template'>
                    <Setter.Value>
                        <ControlTemplate TargetType='ScrollBar'>
                            <Grid Background='Transparent'>
                                <Grid.RowDefinitions>
                                    <RowDefinition Height='12'/>
                                    <RowDefinition Height='*'/>
                                    <RowDefinition Height='12'/>
                                </Grid.RowDefinitions>
                                <RepeatButton Grid.Row='0' Style='{StaticResource ScrollLineButtonStyle}' Command='{x:Static ScrollBar.LineUpCommand}'>
                                    <Path Data='M 0 3.5 L 3.5 0 L 7 3.5' Stroke='#64748B' StrokeThickness='1.3' StrokeStartLineCap='Round' StrokeEndLineCap='Round'/>
                                </RepeatButton>
                                <Track Grid.Row='1' x:Name='PART_Track' IsDirectionReversed='True'>
                                    <Track.DecreaseRepeatButton>
                                        <RepeatButton Style='{StaticResource ScrollPageButtonStyle}' Command='{x:Static ScrollBar.PageUpCommand}'/>
                                    </Track.DecreaseRepeatButton>
                                    <Track.Thumb>
                                        <Thumb Style='{StaticResource ScrollThumbStyle}'/>
                                    </Track.Thumb>
                                    <Track.IncreaseRepeatButton>
                                        <RepeatButton Style='{StaticResource ScrollPageButtonStyle}' Command='{x:Static ScrollBar.PageDownCommand}'/>
                                    </Track.IncreaseRepeatButton>
                                </Track>
                                <RepeatButton Grid.Row='2' Style='{StaticResource ScrollLineButtonStyle}' Command='{x:Static ScrollBar.LineDownCommand}'>
                                    <Path Data='M 0 0 L 3.5 3.5 L 7 0' Stroke='#64748B' StrokeThickness='1.3' StrokeStartLineCap='Round' StrokeEndLineCap='Round'/>
                                </RepeatButton>
                            </Grid>
                        </ControlTemplate>
                    </Setter.Value>
                </Setter>
            </Trigger>
            <Trigger Property='Orientation' Value='Horizontal'>
                <Setter Property='Width' Value='Auto'/>
                <Setter Property='Height' Value='10'/>
                <Setter Property='Template'>
                    <Setter.Value>
                        <ControlTemplate TargetType='ScrollBar'>
                            <Grid Background='Transparent'>
                                <Grid.ColumnDefinitions>
                                    <ColumnDefinition Width='12'/>
                                    <ColumnDefinition Width='*'/>
                                    <ColumnDefinition Width='12'/>
                                </Grid.ColumnDefinitions>
                                <RepeatButton Grid.Column='0' Style='{StaticResource ScrollLineButtonStyle}' Command='{x:Static ScrollBar.LineLeftCommand}'>
                                    <Path Data='M 3.5 0 L 0 3.5 L 3.5 7' Stroke='#64748B' StrokeThickness='1.3' StrokeStartLineCap='Round' StrokeEndLineCap='Round'/>
                                </RepeatButton>
                                <Track Grid.Column='1' x:Name='PART_Track' IsDirectionReversed='False'>
                                    <Track.DecreaseRepeatButton>
                                        <RepeatButton Style='{StaticResource ScrollPageButtonStyle}' Command='{x:Static ScrollBar.PageLeftCommand}'/>
                                    </Track.DecreaseRepeatButton>
                                    <Track.Thumb>
                                        <Thumb Style='{StaticResource ScrollThumbStyle}'/>
                                    </Track.Thumb>
                                    <Track.IncreaseRepeatButton>
                                        <RepeatButton Style='{StaticResource ScrollPageButtonStyle}' Command='{x:Static ScrollBar.PageRightCommand}'/>
                                    </Track.IncreaseRepeatButton>
                                </Track>
                                <RepeatButton Grid.Column='2' Style='{StaticResource ScrollLineButtonStyle}' Command='{x:Static ScrollBar.LineRightCommand}'>
                                    <Path Data='M 0 0 L 3.5 3.5 L 0 7' Stroke='#64748B' StrokeThickness='1.3' StrokeStartLineCap='Round' StrokeEndLineCap='Round'/>
                                </RepeatButton>
                            </Grid>
                        </ControlTemplate>
                    </Setter.Value>
                </Setter>
            </Trigger>
        </Style.Triggers>
    </Style>

    <!-- Dark Console Log TextBox -->
    <Style x:Key='DarkScrollThumbStyle' TargetType='Thumb'>
        <Setter Property='OverridesDefaultStyle' Value='True'/>
        <Setter Property='IsTabStop' Value='False'/>
        <Setter Property='Focusable' Value='False'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='Thumb'>
                    <Grid Background='Transparent'>
                        <Border x:Name='thumbBd' Background='#94A3B8' CornerRadius='3.5' Margin='1.5,1'/>
                    </Grid>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter TargetName='thumbBd' Property='Background' Value='#CBD5E1'/>
                        </Trigger>
                        <Trigger Property='IsDragging' Value='True'>
                            <Setter TargetName='thumbBd' Property='Background' Value='#E2E8F0'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style x:Key='DarkScrollBarStyle' TargetType='ScrollBar'>
        <Setter Property='OverridesDefaultStyle' Value='True'/>
        <Setter Property='Width' Value='10'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='ScrollBar'>
                    <Grid Background='Transparent'>
                        <Grid.RowDefinitions>
                            <RowDefinition Height='12'/>
                            <RowDefinition Height='*'/>
                            <RowDefinition Height='12'/>
                        </Grid.RowDefinitions>
                        <RepeatButton Grid.Row='0' Style='{StaticResource DarkScrollLineButtonStyle}' Command='{x:Static ScrollBar.LineUpCommand}'>
                            <Path Data='M 0 3.5 L 3.5 0 L 7 3.5' Stroke='#94A3B8' StrokeThickness='1.3' StrokeStartLineCap='Round' StrokeEndLineCap='Round'/>
                        </RepeatButton>
                        <Track Grid.Row='1' x:Name='PART_Track' IsDirectionReversed='True'>
                            <Track.DecreaseRepeatButton>
                                <RepeatButton Style='{StaticResource ScrollPageButtonStyle}' Command='{x:Static ScrollBar.PageUpCommand}'/>
                            </Track.DecreaseRepeatButton>
                            <Track.Thumb>
                                <Thumb Style='{StaticResource DarkScrollThumbStyle}'/>
                            </Track.Thumb>
                            <Track.IncreaseRepeatButton>
                                <RepeatButton Style='{StaticResource ScrollPageButtonStyle}' Command='{x:Static ScrollBar.PageDownCommand}'/>
                            </Track.IncreaseRepeatButton>
                        </Track>
                        <RepeatButton Grid.Row='2' Style='{StaticResource DarkScrollLineButtonStyle}' Command='{x:Static ScrollBar.LineDownCommand}'>
                            <Path Data='M 0 0 L 3.5 3.5 L 7 0' Stroke='#94A3B8' StrokeThickness='1.3' StrokeStartLineCap='Round' StrokeEndLineCap='Round'/>
                        </RepeatButton>
                    </Grid>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style x:Key='TerminalLogBoxStyle' TargetType='TextBox'>
        <Setter Property='Foreground' Value='#E2E8F0'/>
        <Setter Property='CaretBrush' Value='#38BDF8'/>
        <Setter Property='SelectionBrush' Value='#0284C7'/>
        <Setter Property='Background' Value='Transparent'/>
        <Setter Property='BorderThickness' Value='0'/>
        <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='TextBox'>
                    <Border x:Name='logBd' Background='Transparent' BorderBrush='Transparent' BorderThickness='1.5' CornerRadius='8'>
                        <Border.Resources>
                            <Style TargetType='ScrollBar' BasedOn='{StaticResource DarkScrollBarStyle}'/>
                        </Border.Resources>
                        <ScrollViewer x:Name='PART_ContentHost' VerticalScrollBarVisibility='{TemplateBinding VerticalScrollBarVisibility}' HorizontalScrollBarVisibility='{TemplateBinding HorizontalScrollBarVisibility}'/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsKeyboardFocused' Value='True'>
                            <Setter TargetName='logBd' Property='BorderBrush' Value='#38BDF8'/>
                        </Trigger>
                        <Trigger Property='IsKeyboardFocusWithin' Value='True'>
                            <Setter TargetName='logBd' Property='BorderBrush' Value='#38BDF8'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Modern ComboBox & Item Styles (supports both non-editable & editable ComboBox) -->
    <ControlTemplate x:Key='ComboBoxToggleTemplate' TargetType='ToggleButton'>
        <Border x:Name='border' Background='#FFFFFF' BorderBrush='#CBD5E1' BorderThickness='1' CornerRadius='9'>
            <Grid>
                <Grid.ColumnDefinitions>
                    <ColumnDefinition/>
                    <ColumnDefinition Width='32'/>
                </Grid.ColumnDefinitions>
                <Path Grid.Column='1' Data='M 0 0 L 4.5 4.5 L 9 0' Stroke='#64748B' StrokeThickness='1.6' StrokeStartLineCap='Round' StrokeEndLineCap='Round' HorizontalAlignment='Center' VerticalAlignment='Center'/>
            </Grid>
        </Border>
        <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'>
                <Setter TargetName='border' Property='BorderBrush' Value='#60A5FA'/>
            </Trigger>
            <Trigger Property='IsChecked' Value='True'>
                <Setter TargetName='border' Property='BorderBrush' Value='#2563EB'/>
            </Trigger>
            <Trigger Property='IsEnabled' Value='False'>
                <Setter TargetName='border' Property='Background' Value='#F1F5F9'/>
                <Setter TargetName='border' Property='BorderBrush' Value='#E2E8F0'/>
            </Trigger>
        </ControlTemplate.Triggers>
    </ControlTemplate>

    <Style x:Key='ModernComboBoxItemStyle' TargetType='ComboBoxItem'>
        <Setter Property='Padding' Value='10,7'/>
        <Setter Property='Margin' Value='2,1'/>
        <Setter Property='Foreground' Value='#0F172A'/>
        <Setter Property='Cursor' Value='Hand'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='ComboBoxItem'>
                    <Border x:Name='bd' Background='Transparent' CornerRadius='6' Padding='{TemplateBinding Padding}'>
                        <ContentPresenter VerticalAlignment='Center'/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsHighlighted' Value='True'>
                            <Setter TargetName='bd' Property='Background' Value='#EFF6FF'/>
                            <Setter Property='Foreground' Value='#1D4ED8'/>
                        </Trigger>
                        <Trigger Property='IsSelected' Value='True'>
                            <Setter TargetName='bd' Property='Background' Value='#DBEAFE'/>
                            <Setter Property='Foreground' Value='#1E40AF'/>
                            <Setter Property='FontWeight' Value='SemiBold'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style x:Key='ModernComboBoxStyle' TargetType='ComboBox'>
        <Setter Property='Foreground' Value='#0F172A'/>
        <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
        <Setter Property='ScrollViewer.HorizontalScrollBarVisibility' Value='Auto'/>
        <Setter Property='ScrollViewer.VerticalScrollBarVisibility' Value='Auto'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='ComboBox'>
                    <Grid x:Name='MainGrid' SnapsToDevicePixels='True'>
                        <ToggleButton x:Name='ToggleButton' Template='{StaticResource ComboBoxToggleTemplate}' Focusable='False'
                                      IsChecked='{Binding IsDropDownOpen, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}' ClickMode='Press'/>
                        <Border x:Name='FocusRing' CornerRadius='9' BorderThickness='1.5' BorderBrush='Transparent' IsHitTestVisible='False'/>
                        <ContentPresenter x:Name='ContentSite' IsHitTestVisible='False'
                                          Content='{TemplateBinding SelectionBoxItem}'
                                          ContentTemplate='{TemplateBinding SelectionBoxItemTemplate}'
                                          ContentTemplateSelector='{TemplateBinding ItemTemplateSelector}'
                                          Margin='12,4,34,4' VerticalAlignment='Center' HorizontalAlignment='Left'/>
                        <TextBox x:Name='PART_EditableTextBox' Style='{x:Null}' Background='Transparent' BorderThickness='0'
                                 Foreground='#0F172A' CaretBrush='#2563EB' SelectionBrush='#93C5FD'
                                 HorizontalAlignment='Stretch' VerticalAlignment='Center' VerticalContentAlignment='Center'
                                 Margin='10,4,34,4' Focusable='True' Visibility='Hidden' IsReadOnly='{TemplateBinding IsReadOnly}'/>
                        <Popup x:Name='PART_Popup' Placement='Bottom' IsOpen='{TemplateBinding IsDropDownOpen}'
                               AllowsTransparency='True' Focusable='False' PopupAnimation='Slide'>
                            <Grid x:Name='DropDown' SnapsToDevicePixels='True'
                                  MinWidth='{TemplateBinding ActualWidth}' MaxHeight='{TemplateBinding MaxDropDownHeight}' Margin='0,4,0,8'>
                                <Border Background='#FFFFFF' BorderBrush='#CBD5E1' BorderThickness='1' CornerRadius='9' Padding='4'>
                                    <Border.Effect>
                                        <DropShadowEffect Color='#0F172A' BlurRadius='14' ShadowDepth='4' Direction='270' Opacity='0.12'/>
                                    </Border.Effect>
                                    <ScrollViewer SnapsToDevicePixels='True'>
                                        <StackPanel IsItemsHost='True' KeyboardNavigation.DirectionalNavigation='Contained'/>
                                    </ScrollViewer>
                                </Border>
                            </Grid>
                        </Popup>
                    </Grid>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsEditable' Value='True'>
                            <Setter Property='IsTabStop' Value='False'/>
                            <Setter TargetName='PART_EditableTextBox' Property='Visibility' Value='Visible'/>
                            <Setter TargetName='ContentSite' Property='Visibility' Value='Hidden'/>
                        </Trigger>
                        <Trigger Property='IsKeyboardFocused' Value='True'>
                            <Setter TargetName='FocusRing' Property='BorderBrush' Value='#2563EB'/>
                            <Setter TargetName='FocusRing' Property='Effect'>
                                <Setter.Value>
                                    <DropShadowEffect Color='#3B82F6' BlurRadius='8' ShadowDepth='0' Opacity='0.22'/>
                                </Setter.Value>
                            </Setter>
                        </Trigger>
                        <Trigger Property='IsKeyboardFocusWithin' Value='True'>
                            <Setter TargetName='FocusRing' Property='BorderBrush' Value='#2563EB'/>
                            <Setter TargetName='FocusRing' Property='Effect'>
                                <Setter.Value>
                                    <DropShadowEffect Color='#3B82F6' BlurRadius='8' ShadowDepth='0' Opacity='0.22'/>
                                </Setter.Value>
                            </Setter>
                        </Trigger>
                        <Trigger Property='IsEnabled' Value='False'>
                            <Setter Property='Foreground' Value='#94A3B8'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Modern Manifest Table Styles -->
    <Style x:Key='ModernListViewStyle' TargetType='ListView'>
        <Setter Property='Background' Value='#FFFFFF'/>
        <Setter Property='BorderBrush' Value='#E2E8F0'/>
        <Setter Property='BorderThickness' Value='1'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='ListView'>
                    <Border Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}' CornerRadius='10' ClipToBounds='True'>
                        <ScrollViewer Style='{DynamicResource {x:Static GridView.GridViewScrollViewerStyleKey}}'>
                            <ItemsPresenter/>
                        </ScrollViewer>
                    </Border>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style x:Key='GridHeaderGripperStyle' TargetType='Thumb'>
        <Setter Property='Width' Value='8'/>
        <Setter Property='Background' Value='Transparent'/>
        <Setter Property='Cursor' Value='SizeWE'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='Thumb'>
                    <Border Background='{TemplateBinding Background}' Padding='3,4'>
                        <Border x:Name='gripLine' Width='1' Background='#CBD5E1' HorizontalAlignment='Center'/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter TargetName='gripLine' Property='Background' Value='#2563EB'/>
                        </Trigger>
                        <Trigger Property='IsDragging' Value='True'>
                            <Setter TargetName='gripLine' Property='Background' Value='#1D4ED8'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style x:Key='GridHeaderStyle' TargetType='GridViewColumnHeader'>
        <Setter Property='Background' Value='#F8FAFC'/>
        <Setter Property='Foreground' Value='#475569'/>
        <Setter Property='FontWeight' Value='SemiBold'/>
        <Setter Property='FontSize' Value='12'/>
        <Setter Property='Padding' Value='10,7'/>
        <Setter Property='HorizontalContentAlignment' Value='Left'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='GridViewColumnHeader'>
                    <Grid SnapsToDevicePixels='True'>
                        <Border x:Name='hdrBd' Background='{TemplateBinding Background}' BorderBrush='#E2E8F0' BorderThickness='0,0,0,1' Padding='{TemplateBinding Padding}'>
                            <ContentPresenter HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalAlignment='Center' RecognizesAccessKey='True'/>
                        </Border>
                        <Thumb x:Name='PART_HeaderGripper' Style='{StaticResource GridHeaderGripperStyle}' HorizontalAlignment='Right' Margin='0,0,-4,0'/>
                    </Grid>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter TargetName='hdrBd' Property='Background' Value='#F1F5F9'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style x:Key='ModernListViewItemStyle' TargetType='ListViewItem'>
        <Setter Property='Foreground' Value='#1E293B'/>
        <Setter Property='Padding' Value='4,5'/>
        <Setter Property='HorizontalContentAlignment' Value='Stretch'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='ListViewItem'>
                    <Border x:Name='row' Background='Transparent' BorderBrush='#F1F5F9' BorderThickness='0,0,0,1' Padding='{TemplateBinding Padding}'>
                        <GridViewRowPresenter VerticalAlignment='Center'/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter TargetName='row' Property='Background' Value='#F8FAFF'/>
                        </Trigger>
                        <Trigger Property='IsSelected' Value='True'>
                            <Setter TargetName='row' Property='Background' Value='#DBEAFE'/>
                            <Setter Property='Foreground' Value='#1E3A8A'/>
                        </Trigger>
                        <MultiTrigger>
                            <MultiTrigger.Conditions>
                                <Condition Property='IsSelected' Value='True'/>
                                <Condition Property='Selector.IsSelectionActive' Value='False'/>
                            </MultiTrigger.Conditions>
                            <Setter TargetName='row' Property='Background' Value='#F1F5F9'/>
                            <Setter Property='Foreground' Value='#334155'/>
                        </MultiTrigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <DataTemplate x:Key='PartitionCellTemplate'>
        <TextBlock Text='{Binding Partition}' FontFamily='Consolas, Microsoft YaHei UI' FontWeight='SemiBold' Foreground='#0F172A' Margin='4,0' VerticalAlignment='Center'/>
    </DataTemplate>

    <DataTemplate x:Key='GroupBadgeCellTemplate'>
        <Border Background='{Binding GroupBackground}' BorderBrush='{Binding GroupBorder}' BorderThickness='1' CornerRadius='999' Padding='8,2' HorizontalAlignment='Left'>
            <TextBlock Text='{Binding Group}' Foreground='{Binding GroupForeground}' FontSize='11' FontWeight='SemiBold'/>
        </Border>
    </DataTemplate>

    <DataTemplate x:Key='PathCellTemplate'>
        <TextBlock Text='{Binding Path}' ToolTip='{Binding Path}' Foreground='#64748B' FontSize='12' TextTrimming='CharacterEllipsis' Margin='4,0' VerticalAlignment='Center'/>
    </DataTemplate>

</ResourceDictionary>";
        return (ResourceDictionary)XamlReader.Parse(xaml);
    }

    private sealed class PlanRow
    {
        public string Partition { get; private set; }
        public string Group { get; private set; }
        public string Path { get; private set; }
        public Brush GroupForeground { get; private set; }
        public Brush GroupBackground { get; private set; }
        public Brush GroupBorder { get; private set; }

        internal PlanRow(string partition, string group, string path)
        {
            Partition = partition;
            Group = group;
            Path = path;
            switch (group)
            {
                case "引导阶段":
                    GroupForeground = Paint(0x4338CA);
                    GroupBackground = Paint(0xEEF2FF);
                    GroupBorder = Paint(0xC7D2FE);
                    break;
                case "必需":
                    GroupForeground = BlueDark;
                    GroupBackground = BlueTint;
                    GroupBorder = BlueBorder;
                    break;
                case "可选":
                    GroupForeground = Green;
                    GroupBackground = GreenTint;
                    GroupBorder = GreenBorder;
                    break;
                case "已排除":
                    GroupForeground = Amber;
                    GroupBackground = AmberTint;
                    GroupBorder = AmberBorder;
                    break;
                default:
                    GroupForeground = SecondaryInk;
                    GroupBackground = SubtleFill;
                    GroupBorder = Line;
                    break;
            }
        }
    }

    private sealed class FolderOwner : Forms.IWin32Window
    {
        public IntPtr Handle { get; private set; }
        internal FolderOwner(IntPtr handle) { Handle = handle; }
    }

    [STAThread]
    internal static int Main(string[] args)
    {
        bool checkBundle = args.Length == 1 && args[0] == "--check-bundle";
        try
        {
            using (var session = new DesktopToolSession())
            {
                if (checkBundle)
                {
                    session.Prepare();
                    return 0;
                }
                var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                return app.Run(new FlashDesktop(new FlashOperations(session.Run), session));
            }
        }
        catch (Exception ex)
        {
            if (!checkBundle)
            {
                string message = ex.GetBaseException().Message.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (string.IsNullOrWhiteSpace(message)) message = "发生未知错误。";
                MessageBox.Show(message, "欧加真刷机工具 · 错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return 1;
        }
    }
}
