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
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

internal sealed class FlashDesktop : Window
{
    private static readonly Brush Canvas = Paint(0xF3F3F3);
    private static readonly Brush Ink = Paint(0x21252A);
    private static readonly Brush Muted = Paint(0x545D68);
    private static readonly Brush Line = Paint(0xDCE0E5);
    private static readonly Brush Blue = Paint(0x0470E6);
    private static readonly Brush BlueDark = Paint(0x064F9F);
    private static readonly Brush BlueTint = Paint(0xE8F2FF);
    private static readonly Brush Red = Paint(0xAF2936);
    private static readonly Brush RedTint = Paint(0xFDECEF);
    private static readonly Brush Green = Paint(0x237349);
    private static readonly Brush Amber = Paint(0x8B5600);
    private static readonly Brush White = Brushes.White;
    private static readonly Style CompactButton = MakeButtonStyle();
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

    private TextBlock activityText, deviceText, probeWarning, planText, rebootText, customTargetText;
    private Border activityBadge;
    private TextBox logBox, folderPath, flashPayloadPath, flashOutputPath, unpackPayloadPath, unpackOutputPath, customImagePath;
    private Button copyLog, preflightButton, keepButton, wipeButton, unpackButton, setupAdb, detectConnection, customFlashButton;
    private ComboBox devicePicker, customPartition;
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
        Title = "欧加真刷机工具";
        Width = 1160;
        Height = 740;
        MinWidth = 790;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Canvas;
        Foreground = Ink;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        FontSize = 13;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        Content = BuildLayout();
        ShowPage(0);
        SetActivity("就绪", Muted, Canvas);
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
        SetActivity("等待设备探测结束…", Muted, Canvas);
        UpdateControls();
        await pending;
        closingAfterProbe = false;
        Close();
    }

    private Grid BuildLayout()
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(61) });
        root.RowDefinitions.Add(new RowDefinition());

        var header = new DockPanel { LastChildFill = true };
        activityText = Text("", 12, Muted);
        activityBadge = new Border
        {
            CornerRadius = new CornerRadius(5), Padding = new Thickness(10, 4, 10, 4),
            VerticalAlignment = VerticalAlignment.Center, Child = activityText
        };
        DockPanel.SetDock(activityBadge, Dock.Right);
        header.Children.Add(activityBadge);
        var identity = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var mark = new Border
        {
            Width = 31, Height = 31, Background = Blue, CornerRadius = new CornerRadius(6),
            Child = BuildIcon("\uE8AD", 16, White)
        };
        ((TextBlock)mark.Child).HorizontalAlignment = HorizontalAlignment.Center;
        identity.Children.Add(mark);
        var name = Heading("欧加真刷机工具", 17);
        name.Margin = new Thickness(10, 0, 0, 0);
        name.VerticalAlignment = VerticalAlignment.Center;
        identity.Children.Add(name);
        header.Children.Add(identity);
        root.Children.Add(new Border
        {
            Background = White, BorderBrush = Line, BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(16, 0, 16, 0), Child = header
        });

        var body = new Grid { Margin = new Thickness(12) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(116) });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(264) });
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        var nav = new StackPanel();
        var navLabel = Text("功能", 12, Muted);
        navLabel.Margin = new Thickness(8, 3, 0, 8);
        nav.Children.Add(navLabel);
        string[] labels = { "刷机", "解包", "重启", "镜像刷入" };
        string[] symbols = { "\uE945", "\uE838", "\uE72C", "\uE898" };
        for (int i = 0; i < labels.Length; i++)
        {
            int page = i;
            Button link = MakeButton(labels[i], symbols[i]);
            link.HorizontalContentAlignment = HorizontalAlignment.Left;
            link.Margin = new Thickness(0, 0, 0, 4);
            link.MinHeight = 36;
            link.Click += delegate { ShowPage(page); };
            navigation[i] = link;
            nav.Children.Add(link);
        }
        body.Children.Add(Surface(nav, new Thickness(8, 11, 8, 11)));

        pages[0] = BuildFlashPage();
        pages[1] = BuildUnpackPage();
        pages[2] = BuildRebootPage();
        pages[3] = BuildCustomFlashPage();
        var pageHost = new Grid();
        foreach (StackPanel page in pages) pageHost.Children.Add(page);
        mainScroll = new ScrollViewer
        {
            Content = pageHost, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false
        };
        var main = Surface(mainScroll, new Thickness(0));
        main.Margin = new Thickness(10, 0, 10, 0);
        Grid.SetColumn(main, 1);
        body.Children.Add(main);

        var right = new Grid();
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition());
        Grid.SetColumn(right, 2);
        body.Children.Add(right);
        right.Children.Add(Surface(BuildDevices(), new Thickness(12)));
        var log = Surface(BuildLog(), new Thickness(12));
        log.Margin = new Thickness(0, 10, 0, 0);
        Grid.SetRow(log, 1);
        right.Children.Add(log);
        return root;
    }

    private StackPanel BuildFlashPage()
    {
        var page = Page("刷机");
        page.Children.Add(Heading("镜像来源", 13));
        var sources = new WrapPanel { Margin = new Thickness(0, 8, 0, 10) };
        var imageFolder = new RadioButton
        {
            Content = "镜像文件夹", GroupName = "镜像来源", IsChecked = true,
            Margin = new Thickness(0, 0, 16, 2), VerticalContentAlignment = VerticalAlignment.Center
        };
        var payloadFile = new RadioButton
        {
            Content = "payload.bin", GroupName = "镜像来源", Margin = new Thickness(0, 0, 0, 2),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        sources.Children.Add(imageFolder);
        sources.Children.Add(payloadFile);
        page.Children.Add(sources);

        folderFields = new StackPanel();
        payloadFields = new StackPanel { Visibility = Visibility.Collapsed };
        folderFields.Children.Add(PathField("镜像文件夹", false, false, out folderPath));
        payloadFields.Children.Add(PathField("payload.bin 文件", true, false, out flashPayloadPath));
        payloadFields.Children.Add(PathField("空的解包输出目录", false, true, out flashOutputPath));
        page.Children.Add(folderFields);
        page.Children.Add(payloadFields);
        preflightButton = MakeButton("预检", "\uE9D9");
        SetMainButton(preflightButton, true);
        preflightButton.HorizontalAlignment = HorizontalAlignment.Left;
        preflightButton.Click += delegate { Preflight(); };
        page.Children.Add(preflightButton);

        page.Children.Add(Divider());
        page.Children.Add(Heading("镜像清单", 13));
        planText = Text("", 12, Muted);
        planText.TextWrapping = TextWrapping.Wrap;
        planText.Margin = new Thickness(0, 5, 0, 8);
        page.Children.Add(planText);
        var columns = new GridView();
        columns.Columns.Add(new GridViewColumn { Header = "分区", Width = 116, DisplayMemberBinding = new Binding("Partition") });
        columns.Columns.Add(new GridViewColumn { Header = "类别", Width = 86, DisplayMemberBinding = new Binding("Group") });
        var pathCell = new FrameworkElementFactory(typeof(TextBlock));
        pathCell.SetBinding(TextBlock.TextProperty, new Binding("Path"));
        pathCell.SetBinding(FrameworkElement.ToolTipProperty, new Binding("Path"));
        pathCell.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        columns.Columns.Add(new GridViewColumn
        {
            Header = "镜像路径", Width = 400, CellTemplate = new DataTemplate { VisualTree = pathCell }
        });
        planList = new ListView
        {
            View = columns, BorderBrush = Line, BorderThickness = new Thickness(1),
            Height = 220, Margin = new Thickness(0, 0, 0, 10), Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetName(planList, "预检镜像清单");
        ScrollViewer.SetHorizontalScrollBarVisibility(planList, ScrollBarVisibility.Auto);
        page.Children.Add(planList);

        var actions = new WrapPanel { Margin = new Thickness(0, 2, 0, 3) };
        keepButton = MakeButton("保留数据刷入", null);
        keepButton.Margin = new Thickness(0, 0, 8, 6);
        SetMainButton(keepButton, true);
        keepButton.Click += delegate { StartFlash(false); };
        actions.Children.Add(keepButton);
        wipeButton = MakeButton("清除数据刷入", null);
        wipeButton.Foreground = Red;
        wipeButton.BorderBrush = Paint(0xE7BAC0);
        wipeButton.Margin = new Thickness(0, 0, 0, 6);
        wipeButton.Click += delegate { StartFlash(true); };
        actions.Children.Add(wipeButton);
        page.Children.Add(actions);
        AddNote(page, "刷入起始模式：Bootloader Fastboot。请确认镜像与机型匹配，并先备份。", Amber);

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
        var page = Page("解包");
        page.Children.Add(PathField("payload.bin 文件", true, false, out unpackPayloadPath));
        page.Children.Add(PathField("空的解包输出目录", false, true, out unpackOutputPath));
        unpackButton = MakeButton("开始解包", "\uE838");
        SetMainButton(unpackButton, true);
        unpackButton.HorizontalAlignment = HorizontalAlignment.Left;
        unpackButton.Click += delegate { Unpack(); };
        page.Children.Add(unpackButton);
        unpackPayloadPath.TextChanged += delegate { UpdateControls(); };
        unpackOutputPath.TextChanged += delegate { UpdateControls(); };
        return page;
    }

    private StackPanel BuildRebootPage()
    {
        var page = Page("重启");
        rebootText = Text("未选择设备", 13, Muted);
        rebootText.TextWrapping = TextWrapping.Wrap;
        rebootText.Margin = new Thickness(0, 0, 0, 14);
        page.Children.Add(rebootText);
        foreach (bool adb in new[] { true, false })
        {
            if (!adb) page.Children.Add(Divider());
            page.Children.Add(Heading(adb ? "ADB" : "Fastboot / fastbootd", 13));
            AddRebootButton(page, adb, "进入 fastbootd", "fastbootd");
            AddRebootButton(page, adb, "进入 Bootloader", "bootloader");
            AddRebootButton(page, adb, "进入 Recovery", "recovery");
            AddRebootButton(page, adb, "重启到系统", "system");
        }
        return page;
    }

    private void AddRebootButton(StackPanel page, bool adb, string label, string destination)
    {
        Button button = MakeButton(label, "\uE72C");
        button.HorizontalContentAlignment = HorizontalAlignment.Left;
        button.Margin = new Thickness(0, 5, 0, 0);
        AutomationProperties.SetName(button, (adb ? "ADB " : "Fastboot ") + label);
        button.Click += delegate { StartReboot(adb, label, destination); };
        rebootButtons.Add(new KeyValuePair<Button, bool>(button, adb));
        page.Children.Add(button);
    }

    private StackPanel BuildCustomFlashPage()
    {
        var page = Page("刷入自定义镜像");
        customTargetText = Text("未选择 Bootloader Fastboot 设备", 13, Muted);
        customTargetText.TextWrapping = TextWrapping.Wrap;
        customTargetText.Margin = new Thickness(0, 0, 0, 14);
        page.Children.Add(customTargetText);

        var caption = Text("目标分区名", 12, Muted);
        caption.Margin = new Thickness(0, 0, 0, 4);
        page.Children.Add(caption);
        customPartition = new ComboBox
        {
            IsEditable = true, IsTextSearchEnabled = false, MinHeight = 32,
            Margin = new Thickness(0, 0, 0, 10), ItemsSource = new[] { "init_boot", "recovery", "boot" }
        };
        AutomationProperties.SetLabeledBy(customPartition, caption);
        customPartition.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler(delegate { UpdateControls(); }), true);
        customPartition.SelectionChanged += delegate { UpdateControls(); };
        page.Children.Add(customPartition);
        page.Children.Add(PathField("镜像文件路径", true, false, out customImagePath, "镜像文件 (*.img)|*.img|所有文件 (*.*)|*.*"));
        customImagePath.TextChanged += delegate { UpdateControls(); };

        customFlashButton = MakeButton("刷入镜像", "\uE898");
        SetMainButton(customFlashButton, true);
        customFlashButton.HorizontalAlignment = HorizontalAlignment.Left;
        customFlashButton.Click += delegate { StartCustomFlash(); };
        page.Children.Add(customFlashButton);
        return page;
    }

    private StackPanel BuildDevices()
    {
        var panel = new StackPanel();
        panel.Children.Add(Heading("设备", 14));
        deviceText = Text("正在探测…", 12, Muted);
        deviceText.TextWrapping = TextWrapping.Wrap;
        deviceText.Margin = new Thickness(0, 6, 0, 7);
        panel.Children.Add(deviceText);
        devicePicker = new ComboBox { MinHeight = 31, MaxDropDownHeight = 250, IsTextSearchEnabled = true };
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
        probeWarning = Text("", 12, Amber);
        probeWarning.TextWrapping = TextWrapping.Wrap;
        probeWarning.TextTrimming = TextTrimming.CharacterEllipsis;
        probeWarning.MaxHeight = 52;
        probeWarning.Margin = new Thickness(0, 7, 0, 0);
        probeWarning.Visibility = Visibility.Collapsed;
        panel.Children.Add(probeWarning);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 0) };
        detectConnection = MakeButton("检测连接", "\uE72C");
        detectConnection.Click += delegate { StartProbe(true); };
        actions.Children.Add(detectConnection);
        setupAdb = MakeButton("初始化 ADB", null);
        setupAdb.Margin = new Thickness(6, 0, 0, 0);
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
        TextBlock title = Heading("实时日志", 14);
        title.VerticalAlignment = VerticalAlignment.Center;
        bar.Children.Add(title);
        panel.Children.Add(bar);

        logBox = new TextBox
        {
            IsReadOnly = true, IsUndoEnabled = false, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"), FontSize = 12,
            Background = Paint(0xF7F8FA), BorderBrush = Line, Padding = new Thickness(7),
            VerticalContentAlignment = VerticalAlignment.Top
        };
        AutomationProperties.SetName(logBox, "实时日志");
        Grid.SetRow(logBox, 1);
        panel.Children.Add(logBox);
        return panel;
    }

    private void ShowPage(int page)
    {
        for (int i = 0; i < pages.Length; i++)
        {
            bool active = i == page;
            pages[i].Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            navigation[i].Background = active ? BlueTint : White;
            navigation[i].Foreground = active ? BlueDark : Muted;
            navigation[i].FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            navigation[i].BorderBrush = Brushes.Transparent;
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
                string path = Path.IsPathRooted(excluded) ? excluded : Path.Combine(value.Directory, excluded);
                rows.Add(new PlanRow(Path.GetFileNameWithoutExtension(excluded), "已排除", path));
            }
        }
        plan = value;
        planText.Text = PlanSummary(value);
        planList.ItemsSource = rows;
        planList.Visibility = Visibility.Visible;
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
        string title = wipe ? "清除数据刷入" : "保留数据刷入";
        string parts = string.Join("、", checkedPlan.Images.Take(8).Select(image => image.Part));
        if (checkedPlan.Images.Count > 8) parts += " 等 " + checkedPlan.Images.Count + " 个分区";
        string detail = "设备：" + Describe(target) + "\n镜像目录：" + checkedPlan.Directory + "\n" +
            PlanSummary(checkedPlan) + "\n分区：" + parts + "\n\n" +
            (wipe ? "此模式会清除设备数据。请确认备份和机型匹配。" : "此模式不主动清除数据，但不保证数据完整。请确认备份和机型匹配。");
        if (!Confirm(title + "？", detail, "继续", wipe)) return;
        if (wipe && !Confirm("再次确认清除数据", "设备：" + Describe(target) + "\n\n设备数据将被清除，且无法通过本工具恢复。",
            "清除并刷入", true)) return;
        if (!object.ReferenceEquals(plan, checkedPlan)) return;
        RunOperation(title + " → " + Describe(target), target,
            delegate { operations.Flash(target, checkedPlan, wipe, WriteLog); },
            delegate { return "刷入流程已完成；未验证设备是否开机。"; });
    }

    private void StartCustomFlash()
    {
        DeviceStatus target = CurrentTarget();
        if (!customFlashButton.IsEnabled || !IsBootloader(target)) return;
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
            SetActivity("已完成", Green, Paint(0xE9F6EC));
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
        probeWarning.Visibility = warning.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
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
        keepButton.IsEnabled = wipeButton.IsEnabled = available && bootloaderReady && plan != null;
        customFlashButton.IsEnabled = available && bootloaderReady && !string.IsNullOrWhiteSpace(customPartition.Text) &&
            Input(customImagePath).Length > 0;
        customTargetText.Text = bootloaderReady ? "目标：" + Describe(target) : "未选择 Bootloader Fastboot 设备";
        foreach (KeyValuePair<Button, bool> option in rebootButtons)
            option.Key.IsEnabled = available && deviceFresh && (option.Value ? IsAdb(target) : IsFastboot(target));

        if (!deviceFresh)
        {
            deviceText.Text = working ? "操作期间暂停探测" : probing || string.IsNullOrEmpty(probeIssue) ? "正在探测…" : "当前状态无法确认";
            deviceText.Foreground = Muted;
        }
        else if (target != null)
        {
            deviceText.Text = "●  " + DeviceMode(target);
            deviceText.Foreground = IsAdb(target) || IsFastboot(target) ? Green : Amber;
        }
        else if (devices.Length == 0 && adbUsbOpenFailed)
        {
            deviceText.Text = "ADB 无法打开 USB 接口";
            deviceText.Foreground = Amber;
        }
        else if (rebootSerial != null)
        {
            deviceText.Text = "等待原设备重新连接…";
            deviceText.Foreground = Muted;
        }
        else
        {
            deviceText.Text = devices.Length == 0 ? (string.IsNullOrEmpty(probeIssue) ? "未连接" : "未检测到设备") :
                lostSelection ? "原目标已断开，请重新选择" : "请选择目标设备";
            deviceText.Foreground = lostSelection && devices.Length > 0 ? Amber : Muted;
        }
        rebootText.Text = target != null && deviceFresh ? "目标：" + Describe(target) : "未选择可见设备";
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
                Width = 510, SizeToContent = SizeToContent.Height, MaxHeight = 450,
                FontFamily = FontFamily, FontSize = FontSize, Background = White, Foreground = Ink,
                UseLayoutRounding = true
            };
            var layout = new DockPanel { Margin = new Thickness(18) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            Button cancel = MakeButton("取消", null);
            cancel.IsCancel = true;
            cancel.IsDefault = true;
            actions.Children.Add(cancel);
            Button accept = MakeButton(action, null);
            accept.Margin = new Thickness(8, 0, 0, 0);
            SetMainButton(accept, true);
            if (danger) accept.Background = accept.BorderBrush = Red;
            accept.Click += delegate { dialog.DialogResult = true; };
            actions.Children.Add(accept);
            DockPanel.SetDock(actions, Dock.Bottom);
            layout.Children.Add(actions);
            TextBlock message = Text(details, 13, Ink);
            message.TextWrapping = TextWrapping.Wrap;
            layout.Children.Add(new ScrollViewer
            {
                Content = message, Margin = new Thickness(0, 0, 0, 15), MaxHeight = 330,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            });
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
        var group = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 10) };
        var caption = Text(label, 12, Muted);
        caption.Margin = new Thickness(0, 0, 0, 4);
        DockPanel.SetDock(caption, Dock.Top);
        group.Children.Add(caption);
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var box = new TextBox
        {
            MinWidth = 0, MinHeight = 32, Padding = new Thickness(6, 3, 6, 3),
            VerticalContentAlignment = VerticalAlignment.Center, BorderBrush = Line
        };
        input = box;
        AutomationProperties.SetLabeledBy(box, caption);
        row.Children.Add(box);
        Button browse = MakeButton("浏览…", "\uE8B7");
        AutomationProperties.SetName(browse, "浏览" + label);
        browse.Margin = new Thickness(6, 0, 0, 0);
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

    private static StackPanel Page(string title)
    {
        var panel = new StackPanel { Margin = new Thickness(18, 16, 18, 18) };
        TextBlock name = Heading(title, 23);
        name.Margin = new Thickness(0, 0, 0, 17);
        panel.Children.Add(name);
        return panel;
    }

    private static void AddNote(Panel panel, string note, Brush color)
    {
        var text = Text(note, 12, color);
        text.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(text);
    }

    private static Border Surface(UIElement content, Thickness padding)
    {
        return new Border
        {
            Background = White, BorderBrush = Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Padding = padding, Child = content
        };
    }

    private static Border Divider()
    {
        return new Border { Height = 1, Background = Line, Margin = new Thickness(0, 14, 0, 11) };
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
            Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets, Segoe UI Symbol"), FontSize = size,
            Foreground = color, VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static Button MakeButton(string label, string glyph)
    {
        var button = new Button
        {
            Style = CompactButton, Background = White, Foreground = Ink, BorderBrush = Line,
            BorderThickness = new Thickness(1), Padding = new Thickness(9, 4, 9, 4), MinHeight = 32
        };
        SetButtonLabel(button, label, glyph);
        return button;
    }

    private static void SetButtonLabel(Button button, string label, string glyph)
    {
        AutomationProperties.SetName(button, label);
        if (glyph == null) { button.Content = label; return; }
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = BuildIcon(glyph, 13, null);
        icon.ClearValue(TextBlock.ForegroundProperty);
        icon.Margin = new Thickness(0, 0, 6, 0);
        content.Children.Add(icon);
        content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        button.Content = content;
    }

    private static void SetMainButton(Button button, bool includeBorder)
    {
        button.Background = Blue;
        button.BorderBrush = includeBorder ? Blue : Brushes.Transparent;
        button.Foreground = White;
        button.FontWeight = FontWeights.SemiBold;
    }

    private static Style MakeButtonStyle()
    {
        var shape = new FrameworkElementFactory(typeof(Border), "shape");
        shape.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        shape.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        shape.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        shape.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        shape.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(ContentPresenter.ContentProperty, new TemplateBindingExtension(ContentControl.ContentProperty));
        content.SetValue(FrameworkElement.HorizontalAlignmentProperty, new TemplateBindingExtension(Control.HorizontalContentAlignmentProperty));
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        shape.AppendChild(content);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = shape };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BorderBrushProperty, Blue, "shape"));
        template.Triggers.Add(hover);
        var pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.8, "shape"));
        template.Triggers.Add(pressed);
        var focused = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
        focused.Setters.Add(new Setter(Border.BorderBrushProperty, BlueDark, "shape"));
        template.Triggers.Add(focused);
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.5, "shape"));
        template.Triggers.Add(disabled);
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        return style;
    }

    private static Brush Paint(int rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    private sealed class PlanRow
    {
        public string Partition { get; private set; }
        public string Group { get; private set; }
        public string Path { get; private set; }

        internal PlanRow(string partition, string group, string path)
        {
            Partition = partition;
            Group = group;
            Path = path;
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
