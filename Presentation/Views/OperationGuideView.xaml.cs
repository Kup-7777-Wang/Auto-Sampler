using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class OperationGuideView : UserControl
{
    private sealed record Shortcut(string Action, string Description);
    private sealed record Topic(string Name, string? ImageFile = null, string? Caption = null,
        string[]? Steps = null, string? Note = null, Shortcut[]? Shortcuts = null);

    private static readonly (string Name, Topic[] Topics)[] Sections =
    [
        ("开始使用",
        [
            new("连接设备", "connection.jpg", "连接 AS160，示例 COM3",
            [
                "使用 RS232 将已上电的进样器连接到电脑。",
                "在主窗口顶部点「连接设备」，选择仪器对应的 COM 口，再点「连接」。",
                "等待标题栏显示设备已就绪，再开始实机序列。"
            ]),
            new("识别与选择瓶位", "tray.jpg", "AS160 单个样品盘实物，8 列 × 10 排",
            [
                "左右盘分别用 L 和 R 标识。每盘靠操作者的一排从左到右是 1～8，向后逐排递增到 80。",
                "放好样品后，在序列表里单击需要填写的瓶位单元格，再点右侧盘面里的瓶号。",
                "也可以双击瓶位单元格，手动输入 L-1 或 R-1 这样的瓶号。"
            ]),
            new("创建进样器方法", "method.jpg", "进样器方法页，以示例方法展示参数位置",
            [
                "打开左侧「进样器方法」，点「新建方法」并填写名称。",
                "设置洗针和进样模式。满环模式下填写过量体积，单位为 µL。",
                "点「保存方法」，再到进样序列的「进样器方法」列选择已保存的方法。"
            ],
            "当前单通道实机进样采用固件默认后洗。"),
            new("快捷操作", Shortcuts:
            [
                new("打开与关闭帮助", "在主窗口按 F1 打开操作帮助。在帮助窗口按 Esc 关闭。"),
                new("批量插入行", "右键单击要复制的行，选「插入多行…」。按 ↑ 或 ↓ 调整行数，按 Enter 确认。新行插在该行下方，沿用该行配置。"),
                new("填入相同值", "在同一列填好第一格，向下拖选连续单元格。在选区内右键选「向下填充」，可批量设置相同的进样量或进样器方法。"),
                new("连续编号", "首格填入「样品001」，连同下方两格一起选中，右键选「向下序列填充」。后两格会填入「样品002」「样品003」。瓶位也可按 L-79、L-80、R-1 的顺序递增。"),
                new("按盘面选瓶位", "单击瓶位单元格，再点右侧盘面上的瓶号。也可右键选「按盘面选瓶位…」。在稀释序列中，按 Esc 可退出选瓶状态。"),
                new("选择进样器方法", "单击「进样器方法」单元格，再点一次，打开方法列表。"),
                new("勾选全部任务", "点击表头「勾选」旁的复选框，即可全选或取消全选。"),
                new("删除多行", "每个要删除的行至少选中一格，在选区内右键选「删除所选行」。整行数据都会删除。"),
                new("稀释表复制粘贴", "选中数据后按 Ctrl+C，单击目标区域左上角的单元格，按 Ctrl+V 粘贴。已有内容会被覆盖，行数不足时自动补行。"),
                new("重新分配瓶位", "在稀释序列中，单击「自动分配」只补空缺。要重排自动分配的瓶位，右键单击该按钮，选「重新分配自动瓶位」。"),
                new("定位进样错误", "在进样序列校验窗口双击错误明细，跳到该组的第一个出错单元格。"),
                new("调整清洗次数", "在「设备调试」的「手动控制」中，点击清洗次数输入框，按 ↑ 增加一次，按 ↓ 减少一次。")
            ])
        ]),
        ("序列操作",
        [
            new("配置与运行进样", "injection.jpg", "进样序列表及右侧样品盘映射",
            [
                "打开「进样序列」，新建序列或打开已有文件。有需要时点「添加行」。",
                "填写样品名称、进样量、样品位置、方法和采集时间。进样量用 µL，采集时间用 min。",
                "勾选需要执行的行并保存。设备就绪后点「开始序列」，按校验提示修正缺项。",
                "设备通知切阀后开始采集计时。运行状态和采集进度可在表格中查看。"
            ]),
            new("配置与运行稀释", "dilution.jpg", "稀释序列表及瓶位、步骤入口",
            [
                "打开「稀释序列」，填写母液位置、稀释倍数和目标位置。",
                "超过 100 倍时还需指定中间瓶位。也可通过「瓶位设置…」和「自动分配」准备瓶位。",
                "点「计算稀释」，查看右侧「稀释步骤」并核对用量。设备就绪后勾选要执行的行，点「开始稀释」。"
            ],
            "AS160 每步按 1000 µL 定容，界面最高支持 10000 倍稀释。")
        ]),
        ("设备调试",
        [
            new("读取版本和设备参数", "diagnostics.png", "设备调试的参数分类树和顶部版本区",
            [
                "在主窗口顶部点「设备调试」。连接设备后，可分别刷新进样器版本和触发板版本。",
                "从左侧分类树选择参数，再点右侧「读取」。",
                "需要修改时，先核对参数和单位，再执行「写入设备」。保存后核对设备读回值。"
            ],
            "写入位置校准参数会使仪器移动。请先确认盘面和进样针周边具备操作条件。"),
            new("手动控制与恢复", "manual.png", "手动控制页和只读阀状态区",
            [
                "在「设备调试」切换到「手动控制」。设备就绪后可执行进仓、出仓、自检、清洗、吸液或触发设置。",
                "清洗时填写正整数次数和单次体积。阀状态显示设备上报的 Load 或 Inject。",
                "设备需要恢复时点「停止并恢复」，等设备回报空闲后再继续操作。"
            ])
        ])
    ];

    private readonly Size _workArea;
    private readonly List<TreeViewItem> _topics = [];
    private Button _previous = null!;
    private Button _next = null!;
    private int _topicIndex;

    private OperationGuideView(Size workArea)
    {
        _workArea = workArea;
        InitializeComponent();
        Height = Math.Clamp(workArea.Height - 140, 224, 560);
        TopicPicture.Height = Math.Clamp(Height * .48, 130, 278);
        foreach (var (name, topics) in Sections)
        {
            var section = new TreeViewItem { Header = name, IsExpanded = true };
            TopicTree.Items.Add(section);
            foreach (var topic in topics)
            {
                var item = new TreeViewItem { Header = topic.Name, Tag = topic };
                section.Items.Add(item);
                _topics.Add(item);
            }
        }
    }

    internal static WorkbenchDialog Create(Window owner, Size workArea)
    {
        var guide = new OperationGuideView(workArea);
        var window = new WorkbenchDialog(owner, "AS160 操作帮助", "IconQuestion",
            Math.Clamp(workArea.Width - 38, 430, 912), guide);
        guide._previous = window.AddAction("上一步");
        guide._next = window.AddAction("下一步", WorkbenchDialogTone.Primary);
        var close = window.AddAction("关闭");
        guide._previous.Click += (_, _) => guide.SelectTopic(guide._topicIndex - 1);
        guide._next.Click += (_, _) => guide.SelectTopic(guide._topicIndex + 1);
        close.Click += (_, _) => window.Close();
        window.InputBindings.Add(new KeyBinding(ApplicationCommands.Close, Key.Escape, ModifierKeys.None));
        window.CommandBindings.Add(new CommandBinding(ApplicationCommands.Close, (_, _) => window.Close()));
        window.ContentRendered += (_, _) =>
        {
            guide.SelectTopic(0);
            guide._topics[0].Focus();
        };
        return window;
    }

    private void TopicSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not TreeViewItem item)
            return;
        if (item.Tag is not Topic)
            item = (TreeViewItem)item.Items[0];
        var topic = (Topic)item.Tag;
        _topicIndex = _topics.IndexOf(item);
        TopicTitle.Text = topic.Name;
        ShortcutList.ItemsSource = topic.Shortcuts;
        PicturePanel.Visibility = topic.ImageFile is null ? Visibility.Collapsed : Visibility.Visible;
        PictureCaption.Text = topic.Caption;
        TopicPicture.Source = topic.ImageFile is null ? null : new BitmapImage(new Uri(
            $"pack://application:,,,/IonAutosampler;component/Presentation/Assets/OperationGuide/{topic.ImageFile}",
            UriKind.Absolute));
        TopicSteps.ItemsSource = topic.Steps?.Select((text, index) => new { Number = index + 1, Text = text }).ToArray();
        TopicNote.Text = topic.Note;
        TopicNote.Visibility = string.IsNullOrEmpty(topic.Note) ? Visibility.Collapsed : Visibility.Visible;
        _previous.IsEnabled = _topicIndex > 0;
        _next.IsEnabled = _topicIndex < _topics.Count - 1;
        TopicScroll.ScrollToTop();
    }

    private void SelectTopic(int index)
    {
        if (index < 0 || index >= _topics.Count)
            return;
        var item = _topics[index];
        if (ItemsControl.ItemsControlFromItemContainer(item) is TreeViewItem section)
            section.IsExpanded = true;
        item.IsSelected = true;
        item.BringIntoView();
    }

    private void EnlargePicture(object sender, RoutedEventArgs e)
    {
        if (TopicPicture.Source is not BitmapSource picture || Window.GetWindow(this) is not { } owner)
            return;

        var width = Math.Clamp(_workArea.Width - 40, 360, 1200);
        var height = Math.Clamp(_workArea.Height - 140, 180, 850);
        var image = new Image { Source = picture, Stretch = System.Windows.Media.Stretch.Uniform, Height = height };
        var dialog = new WorkbenchDialog(owner, TopicTitle.Text, "IconZoom", width, image);
        var close = dialog.AddAction("关闭", cancel: true);
        dialog.ShowWithShade(close);
    }
}
