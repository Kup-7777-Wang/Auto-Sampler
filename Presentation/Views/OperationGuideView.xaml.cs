using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class OperationGuideView : UserControl
{
    internal enum Entry { Connection, Injection, Dilution, Method, Tray }

    private sealed record Shortcut(string Action, string Description);
    private sealed record Topic(string Name, string? ImageFile = null, string? Caption = null,
        string[]? Steps = null, string? Note = null, Shortcut[]? Shortcuts = null, Entry? Page = null);

    private static readonly (string Name, Topic[] Topics)[] Sections =
    [
        ("开始使用",
        [
            new("连接设备", "connection.jpg", "连接 AS160，示例端口为 COM3",
            [
                "用 RS232 连接已上电的进样器和电脑。点主窗口顶部的「连接设备」，选择对应的 COM 口，点「连接」。",
                "等待自检完成，核对端口和「已就绪」状态。若显示「连接中断」或「状态已过期」，请检查供电和通信线，再重新连接。",
                "离线时可编辑序列、检查进样配置和计算稀释。看到「模拟」时请确认当前运行方式，模拟不会驱动实机。"
            ], Page: Entry.Connection),
            new("快捷操作", Shortcuts:
            [
                new("打开与关闭帮助", "在主窗口按 F1 进入当前页面的帮助。点左侧目录切换主题，按 Esc 关闭帮助。"),
                new("新增空白行", "点「新增空白行」插入一行，样品名称、瓶位等信息需重新填写。"),
                new("复制一行或多行", "选中来源行，点「复制行」或右键选「复制多行…」。用 ↑ 或 ↓ 调整行数，按 Enter 确认。进样表沿用原配置。稀释表保留母液和倍数，新行另配中间瓶和目标瓶，未启用自动分配的列需手动填写。"),
                new("撤销批量操作", "未编辑单元格文字时，在表格按 Ctrl+Z 或点「撤销」，可退回最近一次批量修改前的配置。每张表只保留一步，开始新的编辑前请先检查结果。"),
                new("填入相同值", "填好首格，在同一列向下连续选择，再右键选「向下填充」。适合批量设置相同的进样量或方法。"),
                new("连续编号", "将「样品001」连同下方两格选中，右键选「向下序列填充」，后两格将填入「样品002」「样品003」。瓶位也可按 L-79、L-80、R-1 递增。"),
                new("按盘面选瓶位", "点瓶位单元格，再点右侧盘面中的瓶号。也可右键选「按盘面选瓶位…」。在稀释表按 Esc 退出选瓶状态。"),
                new("选择进样器方法", "单击「进样器方法」单元格，再点一次打开方法列表。"),
                new("勾选任务", "点「勾选」表头的复选框，批量勾选或取消勾选可编辑的任务。"),
                new("删除多行", "在要删除的每行至少选中一格，在选区内右键选「删除所选…行」。核对行数，删除会移除整行。"),
                new("稀释表复制粘贴", "按 Ctrl+C 复制，选中目标区域左上角，按 Ctrl+V。预览列对应关系、覆盖内容和新增行，确认后写入。"),
                new("锁定或解锁瓶位", "在中间瓶或目标瓶单元格上右键操作。锁形标记表示手动固定，蓝色「自」表示自动分配。解除锁定不会立即换瓶。"),
                new("重新分配瓶位", "「自动分配」只补勾选行的空缺。右键选「重新分配自动瓶位」可重排未被引用的自动瓶位，确认前逐行核对变更。"),
                new("定位进样错误", "双击进样校验窗口中的错误明细，跳到该组第一个出错的单元格。"),
                new("调整清洗次数", "在「设备调试」的「手动控制」中，点清洗次数输入框，按 ↑ 或 ↓ 调整次数。")
            ]),
            new("识别与选择瓶位", "tray.jpg", "AS160 单个样品盘实物，8 列 × 10 排",
            [
                "左盘用 L、右盘用 R。每盘靠操作者的一排从左到右是 1～8，向后逐排递增到 80。装瓶时先确认左右盘和前侧方向。",
                "填写序列时，点瓶位单元格，再点右侧盘面中的瓶号。也可再次点击单元格，输入 L-1 或 R-1。右侧区域收起时，点「展开盘面」或「展开详情」。",
                "在「样品盘」页输入瓶号，按 Enter 查找。点瓶位查看关联任务，点「定位」返回对应的序列行。",
                "点「◆ 共用瓶位」逐一查看两张表共同引用的位置，确认样品用途和先后顺序。共用标记本身不能说明瓶内实际盛放的液体。",
                "在未运行时点「装瓶清单…」，按左右盘的实际排列预览或打印已勾选的任务，逐瓶核对后再启动。"
            ], Page: Entry.Tray)
        ]),
        ("进样与方法",
        [
            new("创建进样器方法", "method.jpg", "进样器方法页，参数位置示意",
            [
                "打开「进样器方法」，点「新建方法」并填写名称。",
                "在「洗针模式」选择「不清洗」「进样前清洗」「进样后清洗」或「进样前后都清洗」。清洗体积以 µL 为单位，可填写 0 或正数。",
                "设置进样模式，满环模式还需填写过量体积，单位为 µL。",
                "点「保存方法」，再到进样序列的「进样器方法」列选用。修改已有方法后点「保存为新版本」，原有序列行仍使用旧版参数。",
                "要更换版本，先选中已保存的新方法，点「比较方法与更新引用…」，在「原方法」中选择旧版，逐项比较参数。",
                "核对受影响的行号和数量，包括未勾选的行。若只更新部分行，事先在进样表选中这些行，再勾选「仅更新进样表中已选中的行」。",
                "点「更新引用」后，只有引用旧版且未锁定的行会改变。如需回退，在进样表点「撤销」。",
                "删除所选方法前，先核对引用行。已引用该版本的行保留原参数。在本次会话中可用「恢复上次移除的方法」找回最近移除的一项。"
            ],
            "洗针模式和清洗体积仅随方法保存，不下发到实机。当前固件固定在进样后清洗，即使选择「不清洗」也会执行后洗。", Page: Entry.Method),
            new("配置与运行进样", "injection.jpg", "进样表格与右侧盘面示意",
            [
                "打开「进样序列」，新建或打开序列。用「新增空白行」填写新任务，或用「复制行」沿用原配置。",
                "填写样品名称、进样量、样品位置、进样器方法和采集时间。实机进样量须大于 0 µL，采集时间用 min。勾选要执行的行并保存。",
                "点「检查序列」可在不发送指令的情况下检查待执行任务。修正错误，特别核对同瓶不同名、缺少样品名和零采集时间等提示。",
                "实机就绪后点「开始序列」。在「进样核对」中逐针检查起始行、瓶位、方法、进样量、可用液量和采集时间，再确认开始。",
                "收到切阀通知后开始采集计时。运行中可滚动查看其他行，点「回到当前针」继续跟随执行进度。"
            ],
            "预计时长只统计采集计时，不含进样、清洗和等待设备的时间。", Page: Entry.Injection),
            new("续跑与补测", Steps:
            [
                "需要中止时点「停止序列」。等待设备确认空闲，查看中断行的瓶位、样品名和切阀通知情况。切阀未确认时也要核对仪器与实际余量。",
                "续跑从下一条勾选的任务开始。核对按钮提示的行号与启动前清单，中断针不会自动重试。",
                "续跑起点之前的行已锁定。需要补测时选中原行，点「复制行」追加到表末，核对样品、瓶位、剩余液量、方法和勾选状态后再运行。",
                "重新打开序列或切换模拟与实机时，务必重新核对起始行和已执行记录，避免重复进样。"
            ])
        ]),
        ("稀释操作",
        [
            new("配置与运行稀释", "dilution.jpg", "稀释表格与右侧步骤区域示意",
            [
                "打开「稀释序列」，填写样品名称、母液位置、稀释倍数和目标位置。超过 100 倍时还需指定中间瓶位。一级稀释请留空中间瓶位。",
                "勾选要执行的任务，点「计算稀释」。在「稀释步骤」核对每一级的取液和加液量，在「全批用量」核对整批用量及空瓶清单。",
                "根据提示修正瓶位、倍数或余量问题。更改勾选、倍数或瓶位后重新计算。仅部分任务可计算时，请勿据此备液。",
                "设备就绪后点「开始稀释」，核对各级路径和实际装瓶。确认无误后点「已核对，开始稀释」。运行中可点「定位当前任务」。",
                "本批一旦下发即锁定。停止或异常后，先核对各级记录、实际液量和瓶位。点「未执行项另建序列」仅复制已勾选且待处理的任务，中断或异常项需另行核查。"
            ],
            "AS160 每级按 1000 µL 定容，最高支持 10000 倍。母液可用量为估算值，稀释液净用量不含管路与清洗消耗。", Page: Entry.Dilution),
            new("批量添加与粘贴", Steps:
            [
                "连续样品可用「批量添加…」。填写名称前缀、编号、数量、倍数、母液和目标瓶起始位置，核对递增方向，点「生成预览」。",
                "逐行核对跳过的瓶位、中间瓶和目标瓶，确认无误再点「添加到序列」。",
                "从表格粘贴时，请保留空白列，确保各行列数一致。点选目标左上角后按 Ctrl+V，在「核对稀释粘贴」中检查每一列的对应关系。",
                "例如从「母液位置」开始粘贴 L-1、10、R-1 三列，末列应写入「目标位置」。若末列实际是二级稀释的中间瓶，改选「末列写入中间瓶位」，再补齐目标瓶。",
                "检查预览中的覆盖或新增内容。只读列不写入。粘贴时，空白的中间瓶和目标瓶单元格保留已有瓶位。确认粘贴后再计算整批用量。"
            ]),
            new("空瓶分配与备液", Steps:
            [
                "打开「瓶位设置…」，设定中间瓶和目标瓶区域、分配方向及已用或保留的瓶位。确认分配区内可用位置已经放置空瓶，再应用设置。",
                "进样表已引用的位置、已用和保留位均不参与新分配。未勾选行已有的瓶位仍然占用，不会再申请空瓶。区域重叠时先使用各自独占的位置，再分配共用区。",
                "编辑或复制勾选行时，已启用并确认的区域会自动补空。也可点「自动分配」核对整表空缺，或右键选「重新分配自动瓶位」。预览中逐行对照新旧瓶位，确认后应用。点击表格下方的核对提示可定位问题单元格。",
                "手动填写的中间瓶和目标瓶会锁定，右键可解除锁定。已供后续任务取液的目标瓶不能单独移位。更改级联关系时，先调整下游母液，或通过粘贴同时修改相关行。",
                "如需对稀释产物进样，可在进样表指定对应的目标瓶。确认两张表中的行号、装瓶状态和执行顺序，先制备产物再进样。启动前须勾选共用瓶位核对项。",
                "点「计算稀释」，在「全批用量」核对每瓶母液的总需求和预计余量、级联取液、稀释液净用量及所需空瓶。注意两表共用瓶位的装瓶顺序。",
                "对照各行的设定倍数、理论倍数和相对偏差。此偏差只反映体积取整，实际余量和稀释结果需由实验员核实。"
            ])
        ]),
        ("设备与记录",
        [
            new("读取与写入参数", "diagnostics.png", "设备调试的参数分类和版本区",
            [
                "在主窗口点「设备调试」。连接后可刷新进样器和触发板版本。从左侧选中参数，点「读取」查看当前值。",
                "输入新值，点「写入设备」。软件会先读取当前值。核对参数名称、单位、原值和拟写入值，确认后才会发送写入命令。",
                "等待保存应答和自动读回核对。若显示「保存未确认」，请等待应答。长时间无应答时，在「连接设备」中重新连接。",
                "若显示「参数待复核」，返回「设备调试」读取提示的参数。核对当前值是否可用，确认后才可继续操作。如有疑问请选择「暂不确认」。"
            ],
            "写入位置校准参数会使仪器移动。请先检查盘面和进样针周围，按设备资料核对两个参数的含义和顺序。"),
            new("手动控制与恢复", "manual.png", "手动控制页和只读阀状态区",
            [
                "在「设备调试」切换到「手动控制」。设备就绪后可执行进仓、出仓、自检、清洗、吸液或设置触发模式。阀状态按设备上报显示。",
                "清洗前核对正整数次数、单次体积和合计体积。吸液前核对吸液量。确认液体余量及废液容器容量后再执行。",
                "设备动作中关闭窗口无法停止仪器。选择继续监视，或请求停止并等待空闲。若显示「待恢复」，点「停止并恢复」并检查仪器状态。",
                "序列运行中确认退出会先请求停止。若无法确认设备空闲，请返回核对，强制退出会断开串口，仪器仍可能继续动作。"
            ]),
            new("查看运行记录", Steps:
            [
                "在主窗口点「运行记录」，从列表选择记录文件，点「刷新记录」查看最新内容。运行中也可查看。",
                "核对实机或模拟模式、任务起始行、进样位置、方法和中断情况。稀释任务请逐级核对下发和确认信息。",
                "记录保存在方法目录下的 RunLogs 文件夹。可从「进样器方法」页点「打开方法目录」查找。",
                "中断后先核对设备状态、样品瓶和实际液量。仅有下发记录时，请勿将该动作视为已经完成。"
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

    internal static WorkbenchDialog Create(Window owner, Size workArea, Entry page)
    {
        var guide = new OperationGuideView(workArea);
        var window = new WorkbenchDialog(owner, $"{owner.Title} 操作帮助", "IconQuestion",
            Math.Clamp(workArea.Width - 38, 430, 912), guide);
        guide._previous = window.AddAction("上一步");
        guide._next = window.AddAction("下一步", WorkbenchDialogTone.Primary);
        var close = window.AddAction("关闭");
        guide._previous.Click += (_, _) => guide.SelectTopic(guide._topicIndex - 1);
        guide._next.Click += (_, _) => guide.SelectTopic(guide._topicIndex + 1);
        close.Click += (_, _) => window.Close();
        window.InputBindings.Add(new KeyBinding(ApplicationCommands.Close, Key.Escape, ModifierKeys.None));
        window.CommandBindings.Add(new CommandBinding(ApplicationCommands.Close, (_, _) => window.Close()));
        window.ContentRendered += (_, _) => guide.OpenPage(page);
        return window;
    }

    internal void OpenPage(Entry page)
    {
        var index = _topics.FindIndex(item => item.Tag is Topic topic && topic.Page == page);
        SelectTopic(Math.Max(0, index));
        _topics[_topicIndex].Focus();
        TopicScroll.ScrollToTop();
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
