using System.Windows;
using System.Windows.Controls;
using Autosampler.Application.Common;
using Autosampler.Domain.Methods;
using Autosampler.Domain.Sequences;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{
    private bool _changingMethod;
    private InjectorMethod? _editingMethod;
    private InjectorMethod? _removedMethod;
    private InjectorMethod? _priorMethodVersion;

    private void MethodWashSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) MethodWash.Tag = e.NewSize.Width >= 530 ? 4 : 2;
    }

    private bool LeaveMethod()
    {
        if (CaptureMethodDraft() == _savedMethodDraft) return true;
        return ConfirmationDialog.Show(this, "方法尚未保存", "切换前是否保存当前方法的修改？", "IconList", "IconWarning",
            new(ConfirmationResult.Cancel, "取消", WorkbenchDialogTone.Normal),
            new(ConfirmationResult.Discard, "放弃修改", WorkbenchDialogTone.Normal),
            new(ConfirmationResult.Save, "保存", WorkbenchDialogTone.Primary)) switch
        {
            ConfirmationResult.Save => TrySaveMethodEditor(),
            ConfirmationResult.Discard => true,
            _ => false
        };
    }

    private void SelectMethod(InjectorMethod? method, bool reload = true)
    {
        _changingMethod = true;
        try
        {
            if (_editingMethod != method) _priorMethodVersion = null;
            _editingMethod = method;
            MethodList.SelectedItem = method;
            DeleteMethodButton.IsEnabled = method is not null;
            if (reload && method != null)
            {
                LoadMethodFields(method);
                MethodList.ScrollIntoView(method);
            }
            UpdateMethodSummary();
        }
        finally { _changingMethod = false; }
    }

    private void UpdateMethodSummary()
    {
        if (MethodReferences == null) return;
        var before = MethodWash.SelectedValue is WashMode.Before or WashMode.BeforeAndAfter;
        var missing = before && (!SequenceInput.TryNumber(MethodWashVolume.Text, out var amount) || amount <= 0);
        MethodWashHint.SetResourceReference(TextBlock.ForegroundProperty, missing ? "Warning" : "Muted");
        MethodWashHint.Text = (missing ? "请填写大于 0 µL 的前洗体积。" :
            before ? "每针先按设定体积清洗 1 次，确认清洗成功且仪器空闲后进样。" : "本方法不执行进样前清洗。") +
            "当前固件固定执行进样后清洗，后洗体积由固件控制。";
        var dirty = CaptureMethodDraft() != _savedMethodDraft;
        SaveMethodButton.Content = _editingMethod != null && dirty ? "保存为新版本" : "保存方法";
        if (!MethodWorkspace.IsEnabled)
        {
            MethodReferences.Text = "序列正在运行。结束后可编辑方法并更新引用。";
            return;
        }
        if (!dirty && _editingMethod is { } saved && _priorMethodVersion is { } prior)
        {
            var pending = Injections.Count(r => !r.IsLocked && r.Method == prior);
            if (pending > 0)
            {
                MethodReferences.Text = $"已保存「{saved.DisplayName}」。仍有 {pending} 行使用「{prior.DisplayName}」，可点「比较方法与更新引用…」核对后切换。";
                return;
            }
        }
        MethodReferences.Text = (dirty ? "有未保存的修改   ·   " : "") + (_editingMethod is { } current
            ? $"{current.DisplayName}   ·   进样序列引用 {Injections.Count(r => r.Method == current)} 行。保存新版本不会更改原引用。"
            : "新建方法。保存后可在进样序列中选用。");
    }

    private void RestoreMethod(object sender, RoutedEventArgs e)
    {
        if (_removedMethod is not { } method || !LeaveMethod()) return;
        HandleFile(() =>
        {
            var restored = SaveToLibrary(method);
            SelectMethod(restored);
            _removedMethod = null;
            RestoreMethodButton.Visibility = Visibility.Collapsed;
            StatusLine.Text = $"已恢复「{restored.DisplayName}」。";
        });
    }

    private void CompareMethods(object sender, RoutedEventArgs e)
    {
        if (_running != null || !SequenceGridEditing.Commit(InjectionGrid))
        {
            StatusLine.Text = "请在运行结束且表格编辑已提交后更新引用。";
            return;
        }
        if (_editingMethod is not { } target || CaptureMethodDraft() != _savedMethodDraft)
        {
            StatusLine.Text = "请先选择或保存要使用的方法，再比较与更新引用。";
            return;
        }
        var options = Injections.Select(r => r.Method).OfType<InjectorMethod>().Concat(Methods)
            .Where(m => m != target).Distinct().OrderByDescending(m => m == _priorMethodVersion &&
                Injections.Any(r => !r.IsLocked && r.Method == m))
            .ThenByDescending(m => m.Name == target.Name).ToArray();
        if (options.Length == 0)
        {
            StatusLine.Text = "尚无其他方法可比较。修改参数并保存为新版本后再试。";
            return;
        }
        static string SavedWash(InjectorMethod method)
        {
            var name = method.Wash switch
            {
                WashMode.Before => "进样前", WashMode.After => "进样后",
                WashMode.BeforeAndAfter => "前后", _ => "不清洗"
            };
            return $"{name} / {method.WashVolume} µL";
        }
        var chosen = InjectionGrid.SelectedCells.Select(c => c.Item).OfType<InjectionRow>().ToHashSet();
        var source = new ComboBox { ItemsSource = options, DisplayMemberPath = "DisplayName", SelectedIndex = 0, Height = 34 };
        var selectedOnly = new CheckBox { Content = "仅更新进样表中已选中的行", IsEnabled = chosen.Count > 0 };
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 14) };
        var body = new StackPanel { Children = { new TextBlock { Text = "原方法", Margin = new Thickness(0, 0, 0, 6) },
            source, summary, selectedOnly } };
        var dialog = new WorkbenchDialog(this, "比较方法与更新引用", "IconLayers", Math.Min(GetCurrentMonitorWorkArea().Width - 55, 530), body);
        var cancel = dialog.AddAction("取消", cancel: true);
        var apply = dialog.AddAction("更新引用", WorkbenchDialogTone.Primary);
        InjectionRow[] matches = [];
        void Refresh()
        {
            if (source.SelectedItem is not InjectorMethod from) return;
            matches = Injections.Where(r => !r.IsLocked && r.Method == from &&
                (selectedOnly.IsChecked != true || chosen.Contains(r))).ToArray();
            summary.Text = $"原方法    {DescribeMethod(from)}\n新方法    {DescribeMethod(target)}\n\n" +
                $"文件中的洗针设置    {SavedWash(from)} → {SavedWash(target)}\n" +
                "前洗按方法体积执行 1 次，后洗由固件固定执行。已锁定行保持原方法。\n" +
                $"将更新 {matches.Length} 行，其中未勾选 {matches.Count(r => !r.Enabled)} 行。" +
                (matches.Length == 0 ? "" : $"\n行号    {string.Join("、", matches.Take(12).Select(r => r.Number))}{(matches.Length > 12 ? "…" : "")}");
            apply.IsEnabled = matches.Length > 0;
        }
        source.SelectionChanged += (_, _) => Refresh();
        selectedOnly.Click += (_, _) => Refresh();
        apply.Click += (_, _) => dialog.Accept();
        Refresh();
        if (dialog.ShowWithShade(cancel) != true || matches.Length == 0 || _running != null) return;
        SaveUndo(true);
        foreach (var row in matches) row.Method = target;
        UpdateMethodSummary();
        StatusLine.Text = $"已将 {matches.Length} 行更新为「{target.DisplayName}」，可在进样序列中撤销。";
    }
}
