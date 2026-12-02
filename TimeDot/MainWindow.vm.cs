using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TimeDot.Core;

namespace TimeDot;

public partial class MainWindow
{
    private readonly ObservableCollection<RecordViewModel> _vms = new();
    private string _searchQuery = "";

    // 快捷回复:展示副本 + 搜索词(实时过滤)
    private readonly ObservableCollection<QuickReplyVm> _quickVms = new();
    private string _quickQuery = "";
    private string? _editingQuickId; // 快捷回复编辑卡当前条目(与新增区同位互斥)

    // 待办:展示副本(与 TodoStore 排序同步) + 筛选词(全部/当日/当周/待完成/已完成) + 搜索词
    private readonly ObservableCollection<TodoVm> _todoVms = new();
    private string _todoFilter = "All";
    private string _todoQuery = "";

    // ---------- 列表刷新 ----------

    private void RefreshList(string? flashId = null)
    {
        var hits = _searchQuery.Length == 0 ? null : _store.Search(_searchQuery).Select(x => x.Id).ToHashSet();
        var sel = _store.Sorted().Where(r => hits == null || hits.Contains(r.Id)).ToList();

        // 就地同步,避免整表重建打断正在编辑的备注
        for (var i = _vms.Count - 1; i >= 0; i--)
            if (sel.All(r => r.Id != _vms[i].Id)) _vms.RemoveAt(i);
        for (var i = 0; i < sel.Count; i++)
        {
            var existing = _vms.FirstOrDefault(v => v.Id == sel[i].Id);
            if (existing == null) _vms.Insert(i, new RecordViewModel(sel[i], _store));
            else
            {
                var cur = _vms.IndexOf(existing);
                if (cur != i) _vms.Move(cur, i);
                existing.Rebind(sel[i]);
            }
        }

        List.ItemsSource = _vms;
        EmptyHint.Visibility = _vms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var vm in _vms) vm.RefreshStats(DateTime.Now);

        if (flashId != null) FlashRow(flashId);
        UpdateRunningVisuals();
    }

    private void FlashRow(string id)
    {
        var vm = _vms.FirstOrDefault(v => v.Id == id);
        if (vm == null) return;
        List.UpdateLayout();
        if (List.ItemContainerGenerator.ContainerFromItem(vm) is not ContentPresenter cp) return;
        if (FindVisualChild<Border>(cp) is not { } row) return;
        row.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.15, 1, TimeSpan.FromMilliseconds(420)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private static T? FindVisualChild<T>(System.Windows.DependencyObject parent) where T : System.Windows.DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T t) return t;
            var r = FindVisualChild<T>(child);
            if (r != null) return r;
        }
        return null;
    }

    // ---------- 快速新建 ----------

    private void AddClick(object sender, RoutedEventArgs e) => AddRecord();

    private void ProjectKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Keyboard.Focus(InUser); e.Handled = true; }
    }

    private void UserKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { AddRecord(); e.Handled = true; }
    }

    private void AddRecord()
    {
        var project = InProject.Text.Trim();
        var user = InUser.Text.Trim();
        if (project.Length == 0)
        {
            // 空项目号:轻闪提示,不生成空记录
            var a = new DoubleAnimation(1, 0.4, TimeSpan.FromMilliseconds(150)) { AutoReverse = true };
            InProject.BeginAnimation(OpacityProperty, a);
            Keyboard.Focus(InProject);
            return;
        }
        var r = _store.Add(project, user);
        InProject.Clear();
        InUser.Clear();
        SendEmotion("30"); // 开心(新增记录)
        // 1.5 秒后恢复平静/专注
        _ = Task.Delay(1500).ContinueWith(_ =>
            Dispatcher.Invoke(() => SendEmotion(_store.RunningRecord != null ? "22" : "02")));
        RefreshList(r.Id);
        Keyboard.Focus(InProject);
    }

    // ---------- 计时 / 删除 / 备注 ----------

    private void TimerClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not RecordViewModel vm) return;
        var wasRunning = _store.RunningRecord != null;
        _store.ToggleStart(vm.Id);
        var nowRunning = _store.RunningRecord != null;
        // 计时状态变化时触发对应表情
        if (nowRunning && !wasRunning)
        {
            SendEmotion("22"); // 专注
            SendAction("spin");
        }
        else if (!nowRunning && wasRunning)
        {
            SendEmotion("02"); // 平静
            SendAction("burst", 16); // 纸屑庆祝
        }
        RefreshList();
        UpdateTrayText();
    }

    private void DeleteClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not RecordViewModel vm) return;
        if (!vm.ConfirmDelete)
        {
            vm.ConfirmDelete = true;
            SendEmotion("11"); // 紧张(删除确认)
            return; // 第一次点:进入待确认;3 秒未复点自动撤销
        }
        _store.Delete(vm.Id);
        SendEmotion("02"); // 恢复平静
        RefreshList();
    }

    private void NoteLostFocus(object sender, RoutedEventArgs e) { } // 保留挂点:旧备注框已升级为标签区

    // ---------- 时长手动修改(停止计时后点时长弹出) ----------

    private RecordViewModel? _timeEditVm;

    /// <summary>点击行内时长：非进行中才可改，弹出气泡预填当前值(显示格式可直接回车微调)。</summary>
    private void DurationClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not RecordViewModel vm) return;
        if (vm.IsRunning) return; // 进行中不让改：先停止再改
        _timeEditVm = vm;
        TimeEditTitle.Text = $"修改总时长（当前 {vm.DurationText}）";
        TimeEditInput.Text = vm.DurationText;
        TimeEditPopup.PlacementTarget = fe;
        TimeEditPopup.HorizontalOffset = fe.ActualWidth - 244; // 右缘对齐时长右缘,避免溢出屏幕右边界
        TimeEditPopup.IsOpen = true;
        TimeEditInput.SelectAll();
        Dispatcher.BeginInvoke(() => TimeEditInput.Focus(), DispatcherPriority.Input);
    }

    /// <summary>回车提交/Esc 取消；解析失败轻闪输入框不关气泡。</summary>
    private void TimeEditInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { CloseTimeEditPopup(); e.Handled = true; return; }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (_timeEditVm == null) { CloseTimeEditPopup(); return; }
        if (!RecordStore.TryParseDuration(TimeEditInput.Text, out var seconds))
        {
            var a = new DoubleAnimation(1, 0.4, TimeSpan.FromMilliseconds(150)) { AutoReverse = true };
            TimeEditInput.BeginAnimation(OpacityProperty, a);
            return;
        }
        var id = _timeEditVm.Id;
        CloseTimeEditPopup();
        if (_store.AdjustTotal(id, seconds))
        {
            RefreshList(id); // 行内时长/段数/托盘今日累计随之刷新
            UpdateTrayText();
        }
    }

    private void CloseTimeEditPopup()
    {
        TimeEditPopup.IsOpen = false;
        _timeEditVm = null;
    }

    // ---------- 标签气泡 ----------

    private RecordViewModel? _tagPopupVm;

    /// <summary>行首“标签”按钮:弹出气泡,可输入新标签或从历史标签中点选。</summary>
    private void TagBtnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not RecordViewModel vm) return;
        _tagPopupVm = vm;
        TagPopupInput.Clear();
        RefreshTagSuggest();
        TagPopup.PlacementTarget = fe;
        TagPopup.HorizontalOffset = fe.ActualWidth - 244; // 右缘对齐按钮右缘,避免溢出屏幕右边界
        TagPopup.IsOpen = true;
        Dispatcher.BeginInvoke(() => TagPopupInput.Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>重建气泡里的历史标签建议(最近填过的在前,排除该行已有的)。</summary>
    private void RefreshTagSuggest()
    {
        TagPopupSuggest.Children.Clear();
        if (_tagPopupVm == null) return;
        foreach (var t in _store.SuggestTags(_tagPopupVm.Tags))
        {
            var chip = new Button { Content = t, Tag = t, Style = (Style)FindResource("SuggestChip") };
            chip.Click += SuggestChipClick;
            TagPopupSuggest.Children.Add(chip);
        }
        TagPopupSuggestLabel.Visibility = TagPopupSuggest.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SuggestChipClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string t } && _tagPopupVm != null)
        {
            _tagPopupVm.AddTag(t);
            CloseTagPopup();
        }
    }

    private void TagPopupInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { CloseTagPopup(); e.Handled = true; return; }
        if (e.Key == Key.Enter)
        {
            var t = TagPopupInput.Text.Trim();
            if (t.Length > 0 && _tagPopupVm != null) _tagPopupVm.AddTag(t);
            CloseTagPopup();
            e.Handled = true;
        }
    }

    private void CloseTagPopup()
    {
        TagPopup.IsOpen = false;
        _tagPopupVm = null;
    }

    private void TagRemoveClick(object sender, RoutedEventArgs e)
    {
        // 标签芯片的 DataContext 是标签字符串,沿可视树向上找到行视图模型
        if (sender is not FrameworkElement fe || fe.DataContext is not string tag) return;
        DependencyObject? d = fe;
        while (d != null)
        {
            if (d is FrameworkElement f && f.DataContext is RecordViewModel vm)
            {
                vm.RemoveTag(tag);
                return;
            }
            d = System.Windows.Media.VisualTreeHelper.GetParent(d);
        }
    }

    // ---------- 快捷回复(双击球唤出,点击即复制) ----------

    /// <summary>与 QuickReplyStore 就地同步展示副本,避免整表重建打断反馈动画。</summary>
    private void RefreshQuickList()
    {
        var src = _quick.Items;
        for (var i = _quickVms.Count - 1; i >= 0; i--)
            if (src.All(q => q.Id != _quickVms[i].Id)) _quickVms.RemoveAt(i);
        for (var i = 0; i < src.Count; i++)
        {
            var existing = _quickVms.FirstOrDefault(v => v.Id == src[i].Id);
            if (existing == null) _quickVms.Insert(i, new QuickReplyVm(src[i].Id, src[i].Text, _quick.ImagePath(src[i])));
            else
            {
                var cur = _quickVms.IndexOf(existing);
                if (cur != i) { _quickVms.Move(cur, i); cur = i; }
                // 文本/标题或图片内容变化:就地替换刷新行模板与缩略图
                var fresh = new QuickReplyVm(src[i].Id, src[i].Text, _quick.ImagePath(src[i]));
                if (_quickVms[cur].Sig != fresh.Sig) _quickVms[cur] = fresh;
            }
        }
        QuickList.ItemsSource = _quickVms;
        RefreshQuickView();
        // 面板开着时新增/删除条目 → 窗口高度跟随内容重排,避免条目被窗口底边裁掉
        // (搜索过滤不重排:打字时窗口不跳动,列表区保持原尺寸出滚动条)
        if (_mode == Mode.Quick) LayoutQuick();
    }

    /// <summary>按搜索词刷新过滤与空态提示。</summary>
    private void RefreshQuickView()
    {
        var view = CollectionViewSource.GetDefaultView(_quickVms);
        view.Filter = string.IsNullOrEmpty(_quickQuery)
            ? null
            : o => o is QuickReplyVm q && q.Text.Contains(_quickQuery, StringComparison.OrdinalIgnoreCase);
        view.Refresh();

        if (_quickVms.Count == 0)
        {
            QuickEmptyHint.Text = "还没有快捷回复 — 上方输入后回车添加";
            QuickEmptyHint.Visibility = Visibility.Visible;
        }
        else
        {
            var shown = view.Cast<QuickReplyVm>().Count();
            QuickEmptyHint.Text = "无匹配的快捷回复";
            QuickEmptyHint.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void QuickSearchChanged(object sender, TextChangedEventArgs e)
    {
        _quickQuery = QuickSearch.Text.Trim();
        RefreshQuickView();
    }

    /// <summary>搜索框回车:复制首条匹配(高频场景:打两个字母+回车即发送)。</summary>
    private void QuickSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (CollectionViewSource.GetDefaultView(_quickVms).Cast<QuickReplyVm>().FirstOrDefault() is not { } first) return;
        CopyQuick(first);
        FlashQuickHint(first.IsImage ? "已复制图片" : $"已复制：{TrimFor(first.Text, 18)}");
    }

    private void QuickAddClick(object sender, RoutedEventArgs e) => AddQuick();

    private void QuickInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { AddQuick(); e.Handled = true; return; }
        // Ctrl+V:剪贴板有图片时直接粘成图片条目(截图工具复制的位图/资源管理器复制的图片文件)
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && AddQuickImageFromClipboard())
            e.Handled = true;
    }

    private void AddQuick()
    {
        var text = QuickInput.Text.Trim();
        if (text.Length == 0)
        {
            // 空输入:轻闪提示,不入库
            var a = new DoubleAnimation(1, 0.4, TimeSpan.FromMilliseconds(150)) { AutoReverse = true };
            QuickInput.BeginAnimation(OpacityProperty, a);
            return;
        }
        var dup = _quick.Add(text) == null; // 同文已存在不入库
        QuickInput.Clear();
        RefreshQuickList();
        FlashQuickHint(dup ? "已存在，未重复添加" : "已添加");
        Keyboard.Focus(QuickInput);
    }

    /// <summary>图片按钮:文件选择器挑一张图入库(保留原格式字节,内容去重)。</summary>
    private void QuickImageClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择图片添加为快捷回复",
            Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp|所有文件|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var bytes = File.ReadAllBytes(dlg.FileName);
            var caption = Path.GetFileNameWithoutExtension(dlg.FileName);
            var ext = Path.GetExtension(dlg.FileName);
            var dup = _quick.AddImage(caption, bytes, ext) == null;
            RefreshQuickList();
            FlashQuickHint(dup ? "同一张图片已存在" : "已添加图片");
        }
        catch { FlashQuickHint("图片读取失败"); }
    }

    /// <summary>输入框 Ctrl+V:剪贴板有图则粘成图片条目;无图返回 false 让默认文本粘贴继续。</summary>
    private bool AddQuickImageFromClipboard()
    {
        var pngs = CollectClipboardImages();
        if (pngs.Count == 0) return false;
        var caption = $"图片 {DateTime.Now:MM-dd HH:mm}";
        var dup = _quick.AddImage(caption, pngs[0]) == null; // 同图内容去重(重复粘贴不重复入库)
        RefreshQuickList();
        FlashQuickHint(dup ? "同一张图片已存在" : "已添加图片");
        return true;
    }

    /// <summary>条目点击:复制全文或图片,条目内短暂显示"已复制 ✓"(图片条目用面板提示反馈)。</summary>
    private void QuickCopyClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not QuickReplyVm vm) return;
        CopyQuick(vm);
        if (vm.IsImage) { FlashQuickHint("已复制图片"); return; }
        if (sender is Control c && c.Template?.FindName("qt", c) is TextBlock t)
        {
            var orig = vm.Text;
            t.Text = "已复制 ✓";
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(0.9) };
            timer.Tick += (_, _) => { timer.Stop(); t.Text = orig; };
            timer.Start();
        }
    }

    private void QuickRemoveClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not QuickReplyVm vm) return;
        if (_editingQuickId == vm.Id) CancelQuickEdit(); // 删的正是编辑中的条目:编辑卡一并收起
        if (_quick.Remove(vm.Id)) RefreshQuickList();
    }

    /// <summary>行尾铅笔:唤出编辑卡(与新增区同位互斥);图片条目另可换图内容。</summary>
    private void QuickEditClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not QuickReplyVm vm) return;
        _editingQuickId = vm.Id;
        QuickEditText.Text = vm.Text;
        QuickEditImageBtn.Visibility = vm.IsImage ? Visibility.Visible : Visibility.Collapsed;
        QuickEditHint.Text = "";
        QuickEditCard.Visibility = Visibility.Visible;
        QuickAddArea.Visibility = Visibility.Collapsed;
        if (_mode == Mode.Quick) LayoutQuick();
        Keyboard.Focus(QuickEditText);
        QuickEditText.CaretIndex = QuickEditText.Text.Length;
    }

    /// <summary>保存:空内容/与另一条同文拒绝并提示;图片条目此处只改标题,换图走换图钮。</summary>
    private void QuickEditSave(object sender, RoutedEventArgs e)
    {
        if (_editingQuickId == null) return;
        var text = QuickEditText.Text.Trim();
        if (text.Length == 0) { QuickEditHint.Text = "内容不能为空"; return; }
        if (!_quick.UpdateText(_editingQuickId, text)) { QuickEditHint.Text = "已有相同内容"; return; }
        CancelQuickEdit();
        RefreshQuickList();
        FlashQuickHint("已修改");
    }

    private void QuickEditCancel(object sender, RoutedEventArgs e) => CancelQuickEdit();

    private void CancelQuickEdit()
    {
        _editingQuickId = null;
        QuickEditCard.Visibility = Visibility.Collapsed;
        QuickAddArea.Visibility = Visibility.Visible;
        if (_mode == Mode.Quick) LayoutQuick();
    }

    /// <summary>换图:选择器挑图覆盖当前编辑条目的图内容(标题不变,按内容去重)。</summary>
    private void QuickEditImageClick(object sender, RoutedEventArgs e)
    {
        if (_editingQuickId == null) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择图片替换当前快捷回复",
            Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp|所有文件|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var bytes = File.ReadAllBytes(dlg.FileName);
            var ok = _quick.ReplaceImage(_editingQuickId, bytes, Path.GetExtension(dlg.FileName));
            RefreshQuickList();
            QuickEditHint.Text = ok ? "" : "同一张图片已存在";
            if (ok) FlashQuickHint("已替换图片");
        }
        catch { QuickEditHint.Text = "图片读取失败"; }
    }

    /// <summary>Ctrl+Enter 保存、Esc 取消;图片条目 Ctrl+V 粘剪贴板图替换内容(无图让默认文本粘贴)。</summary>
    private void QuickEditKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            QuickEditSave(null!, null!); e.Handled = true; return;
        }
        if (e.Key == Key.Escape) { CancelQuickEdit(); e.Handled = true; return; }
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control
            && _editingQuickId != null && QuickEditImageBtn.Visibility == Visibility.Visible)
        {
            var pngs = CollectClipboardImages();
            if (pngs.Count > 0)
            {
                var ok = _quick.ReplaceImage(_editingQuickId, pngs[0]);
                RefreshQuickList();
                QuickEditHint.Text = ok ? "" : "同一张图片已存在";
                if (ok) FlashQuickHint("已替换图片");
                e.Handled = true;
            }
        }
    }

    /// <summary>统一复制入口:图片条目复制图(位图+文件双格式),文本条目复制文本。</summary>
    private void CopyQuick(QuickReplyVm vm)
    {
        if (vm.IsImage) { CopyQuickImage(vm); return; }
        CopyQuickText(vm);
    }

    /// <summary>图片条目复制:同时放位图与文件路径——聊天输入框可直接粘图,资源管理器/支持文件粘贴的 IM 拿文件。</summary>
    private void CopyQuickImage(QuickReplyVm vm)
    {
        try
        {
            if (vm.ImagePath == null || !File.Exists(vm.ImagePath)) { FlashQuickHint("图片文件缺失"); return; }
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad; // 立即解码并释放文件句柄(文件还要留着)
            bi.UriSource = new Uri(vm.ImagePath);
            bi.EndInit();
            bi.Freeze();
            var data = new DataObject();
            data.SetData(DataFormats.FileDrop, new[] { vm.ImagePath });
            data.SetImage(bi);
            Clipboard.SetDataObject(data, true);
            SendEmotion("30"); // 开心(收到复制)
        }
        catch { /* 剪贴板被占用不致崩溃 */ }
    }

    private void CopyQuickText(QuickReplyVm vm)
    {
        try { Clipboard.SetText(vm.Text); SendEmotion("30"); } // 开心(收到复制)
        catch { /* 剪贴板被占用不致崩溃 */ }
    }

    /// <summary>空态提示短暂改写文案后恢复(反馈通道,平时隐藏)。</summary>
    private void FlashQuickHint(string msg)
    {
        QuickEmptyHint.Text = msg;
        QuickEmptyHint.Visibility = Visibility.Visible;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.4) };
        timer.Tick += (_, _) => { timer.Stop(); RefreshQuickView(); };
        timer.Start();
    }

    private static string TrimFor(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";

    // ---------- 待办(环形菜单唤出;先后依赖思想吸收自 NextTodo) ----------

    /// <summary>连线模式源:非空时点击另一条待办=把它设为源的前置(已有则拆除)。Esc/再点链接钮取消。</summary>
    private TodoVm? _todoLinkSource;
    /// <summary>最近一次删除快照(单删或批量删),供 Ctrl+Z 撤销(NextTodo:每次改动都可撤销)。</summary>
    private readonly List<TodoRemovalSnapshot> _lastRemovedTodos = new();
    /// <summary>批量模式:行点击=选择,操作栏隐藏/恢复/删除;已隐藏条目仅在此模式可见。</summary>
    private bool _todoBatch;
    /// <summary>编辑中的待办 Id(编辑卡与新增区同位互斥)。</summary>
    private string? _editingTodoId;
    /// <summary>等待选分类关闭的待办 Id(三选一弹层期间非空)。</summary>
    private string? _closingTodoId;
    /// <summary>提醒自定义单位(每单位分钟数):分钟/小时/天/周芯片单选,默认小时。</summary>
    private int _remindUnitFactor = 60;
    /// <summary>热力图视图开关:与列表互斥;进入时退批量/编辑/连线/当日钻取。</summary>
    private bool _todoHeat;
    private bool _todoAddOpts; // 添加区时钟钮展开的截止/人员附加行
    /// <summary>添加区标签选中集(常驻芯片点选 + 自填回车收进);随添加生效,收起清空。</summary>
    private readonly List<string> _addTagSel = new();
    /// <summary>编辑卡标签选中集(打开时回填条目已有标签,保存整体替换)。</summary>
    private readonly List<string> _editTagSel = new();
    /// <summary>热力图三态:Day=年格子 / Week=周柱 / Cum=累计曲线。</summary>
    private string _heatMode = "Day";
    /// <summary>当日钻取:热力格点击后只看该日完成(含已隐藏);横幅可返回/清除。</summary>
    private DateTime? _todoDayFilter;
    /// <summary>热力图重建签名(模式+按日计数):数据没变不重画,避免 30s 巡检白扔三百个元素。</summary>
    private string _heatSig = "";
    /// <summary>累计曲线读数:365 天前缀和 + 窗口起点/绘图宽(十字线 handler 用)。</summary>
    private int[]? _heatCumPrefix;
    private DateTime _heatStart;
    private double _heatPlotW;
    private System.Windows.Shapes.Rectangle? _heatGuide;
    private TextBlock? _heatTip;
    /// <summary>周报视图开关:与列表/热力/批量互斥;进入时退批量/编辑/连线/钻取。</summary>
    private bool _todoReport;
    /// <summary>周报结果缓存(按周起点键控):切走再切回不重复请求;重新生成覆盖。</summary>
    private DateTime _reportWeek;
    private string? _reportCache;
    /// <summary>AI 生成中:禁用按钮防重复请求。</summary>
    private bool _reportBusy;
    /// <summary>周报清单重建签名(周起点+完成序列):数据没变不重画(与热力同纪律)。</summary>
    private string _reportSig = "";

    /// <summary>由 Store 条目构造展示项:派生状态(可做/等待/解锁数)在这里算,
    /// 等待项附带"在等谁"的前置文本(最多 2 个,NextTodo 等待中可视化);
    /// 截止色阶/剩余时间在此刻计算,面板开着时由 OnTick 每 30s 重算。</summary>
    private TodoVm MakeTodoVm(TodoItem t, IReadOnlyList<TodoItem> all)
    {
        var blockers = TodoStore.OpenBlockerTexts(t, all);
        var waiting = !t.Done && blockers.Count > 0;
        var hint = blockers.Count == 0 ? ""
            : "：" + string.Join("、", blockers.Select(b => b.Length <= 14 ? b : b[..14] + "…").Take(2))
                   + (blockers.Count > 2 ? "…" : "");
        var now = DateTime.Now;
        var level = TodoStore.DueLevel(t, now);
        var dueText = TodoStore.FormatDue(t.Due, now);
        if (level == 3) dueText = "逾期 · " + dueText;
        else if (level == 2 && DateTime.TryParse(t.Due, System.Globalization.CultureInfo.InvariantCulture,
                     System.Globalization.DateTimeStyles.None, out var due))
        {
            var left = due - now;
            dueText += left.TotalHours < 1 ? $" · 剩 {Math.Max(1, (int)left.TotalMinutes)} 分" : $" · 剩 {(int)left.TotalHours} 时";
        }
        var people = t.People.Count == 0 ? "" : "@" + string.Join(" ", t.People);
        return new TodoVm(t.Id, t.Text, t.Done, waiting, blockers.Count,
            hint, TodoStore.UnlockCount(t.Id, all), t.Created,
            dueText, level, people, t.CloseTag ?? "", t.Hidden, _todoBatch, t.DoneAt, t.Tags);
    }

    /// <summary>与 TodoStore 就地同步展示副本,随后套用当前筛选。</summary>
    private void RefreshTodoList()
    {
        SyncTodoVms();
        ApplyTodoFilter();
        UpdateTodoHeader();
        if (_todoHeat) BuildHeat();
        if (_todoReport) BuildReport();
        // 面板开着时新增/删除/勾选 → 窗口高度跟随内容重排,避免条目被窗口底边裁掉
        // (筛选切换不重排:窗口尺寸稳定,列表区保持原尺寸出滚动条)
        if (_mode == Mode.Todo) LayoutTodo();
    }

    /// <summary>视图数据源:当日钻取(含已隐藏的历史) > 批量(追加已隐藏组) > 已隐藏筛选 > 常规。</summary>
    private List<TodoItem> TodoSrc()
    {
        if (_todoDayFilter != null)
            return _todo.RawItems.Where(t => t.Done).OrderByDescending(t => t.DoneAt ?? "").ToList();
        if (_todoBatch) return _todo.Items.Concat(_todo.HiddenItems).ToList();
        if (_todoFilter == "Hidden") return _todo.HiddenItems.ToList();
        return _todo.Items.ToList();
    }

    /// <summary>同步展示副本(排序:可做在前、等待在后,已完成尾);选中态是唯一可变字段,替换时搬运。</summary>
    private void SyncTodoVms()
    {
        var src = TodoSrc();
        var all = _todo.RawItems;
        for (var i = _todoVms.Count - 1; i >= 0; i--)
            if (src.All(t => t.Id != _todoVms[i].Id)) _todoVms.RemoveAt(i);
        for (var i = 0; i < src.Count; i++)
        {
            var fresh = MakeTodoVm(src[i], all);
            var existing = _todoVms.FirstOrDefault(v => v.Id == src[i].Id);
            if (existing == null) _todoVms.Insert(i, fresh);
            else
            {
                var cur = _todoVms.IndexOf(existing);
                if (cur != i) { _todoVms.Move(cur, i); cur = i; }
                // 任一展示字段变化:就地替换刷新模板触发器与副文本
                // (VM 基本只读,勾选/重新打开必然移位,只 Move 不替换会永远显示旧状态);
                // 选中态是唯一的可变字段,替换时搬过去,批量选择不因刷新丢失
                if (_todoVms[cur].Sig != fresh.Sig)
                {
                    fresh.IsSelected = _todoVms[cur].IsSelected;
                    _todoVms[cur] = fresh;
                }
            }
        }
        TodoList.ItemsSource = _todoVms;
    }

    /// <summary>头部计数:周报 > 热力 > 连线 > 批量 > 双态计数;已隐藏条目始终附带提示(入口在筛选/行尾/批量)。</summary>
    private void UpdateTodoHeader()
    {
        if (_todoReport)
        {
            var ws = TodoStore.WeekStart(DateTime.Today);
            TodoCount.Text = $"本周完成 {_todo.CompletedInRange(ws, ws.AddDays(7)).Count} 条";
            return;
        }
        if (_todoHeat)
        {
            var hs = TodoStore.HeatStats(_todo.DoneHistoryByDay(), DateTime.Today);
            TodoCount.Text = $"近一年完成 {hs.Total} 条 · 活跃 {hs.ActiveDays} 天";
            return;
        }
        var src = _todo.Items;
        var all = _todo.RawItems;
        var open = src.Count(t => !t.Done);
        var waiting = src.Count(t => !t.Done && !TodoStore.IsReady(t, all));
        var hidden = _todo.HiddenItems.Count;
        var hiddenTip = hidden > 0 ? $" · 已隐藏 {hidden}" : "";
        if (_todoBatch)
        {
            TodoCount.Text = $"批量 · 已选 {_todoVms.Count(v => v.IsSelected)}{hiddenTip}";
            return;
        }
        // 连线模式优先占位头部计数,给用户明确的模式反馈
        if (_todoLinkSource != null)
            TodoCount.Text = "连线中:点另一条设为它的前置 · Esc 取消";
        else if (waiting > 0) TodoCount.Text = $"{open - waiting} 项可做 · {waiting} 项等待{hiddenTip}";
        else TodoCount.Text = (open == 0 && src.Count > 0 ? "全部完成 ✓" : $"{open} 项待办") + hiddenTip;
    }

    /// <summary>筛选芯片点击:换词重过滤;进出"已隐藏"需换数据源;离散换筛选重排窗口。</summary>
    private void TodoFilterClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var old = _todoFilter;
        _todoFilter = fe.Tag as string ?? "All";
        if ((_todoFilter == "Hidden") != (old == "Hidden")) SyncTodoVms();
        SyncFilterChips(); // 代码路径换筛选也同步芯片选中态(与真实点击同表现)
        ApplyTodoFilter();
        UpdateTodoHeader();
        TodoScroll.ScrollToHome(); // 离散换筛选 = 新列表,滚动归顶(不留旧列表的中段偏移)
        // 离散换筛选重排窗口:条目骤减时面板 hug 内容,不留大片空白(搜索 typing 仍不重排)
        if (_mode == Mode.Todo) LayoutTodo();
    }

    /// <summary>把当前筛选 + 搜索词套到列表视图上,并区分“真空态”与“无匹配”两种空提示。</summary>
    private void ApplyTodoFilter()
    {
        var view = CollectionViewSource.GetDefaultView(_todoVms);
        // Store 已按可做→等待→完成排序,分组只建一次;刷新时条目会随依赖/完成状态自动换组。
        if (view.GroupDescriptions.Count == 0)
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(TodoVm.Section)));
        var q = _todoQuery;
        // 搜索同时命中内容/相关人员/关闭分类/标签(与速记面板同手感:大小写不敏感子串);
        // 当日钻取叠加在所有筛选之上:只看该日完成的条目
        bool Match(TodoVm v) => (q.Length == 0
            || v.Text.Contains(q, StringComparison.OrdinalIgnoreCase)
            || v.PeopleText.Contains(q, StringComparison.OrdinalIgnoreCase)
            || v.CloseTag.Contains(q, StringComparison.OrdinalIgnoreCase)
            || v.TagsText.Contains(q, StringComparison.OrdinalIgnoreCase))
            && (_todoDayFilter == null || (v.Done && CreatedOn(v.DoneAt) == _todoDayFilter));
        view.Filter = _todoFilter switch
        {
            "Today" => o => o is TodoVm v && CreatedOn(v.Created) == DateTime.Today && Match(v),
            "Week"  => o => o is TodoVm v && InThisWeek(v.Created) && Match(v),
            "Ready" => o => o is TodoVm v && !v.Done && !v.IsWaiting && Match(v), // NextTodo"接下来":只看现在能做的
            "Open"  => o => o is TodoVm v && !v.Done && Match(v),
            "Done"  => o => o is TodoVm v && v.Done && Match(v),
            "Hidden" => o => o is TodoVm v && v.Hidden && Match(v),
            _ => q.Length == 0 && _todoDayFilter == null ? null : o => o is TodoVm v && Match(v),
        };
        view.Refresh();
        var shown = view.Cast<TodoVm>().Count();
        TodoEmptyHint.Text = _todoVms.Count == 0 ? "没有待办 — 添加一条开始"
            : shown == 0 ? (_todoDayFilter != null ? "当日没有完成的待办"
                : _todoFilter == "Hidden" ? "没有已隐藏的待办 — 已完成行尾「隐」可隐藏"
                : q.Length > 0 ? "没有匹配的待办" : "该筛选下无待办") : "";
        TodoEmptyHint.Visibility = _todoHeat || _todoReport ? Visibility.Collapsed
            : shown == 0 || _todoVms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>搜索框实时过滤(与快捷回复同套路)。</summary>
    private void TodoSearchChanged(object sender, TextChangedEventArgs e)
    {
        _todoQuery = TodoSearch.Text.Trim();
        ApplyTodoFilter();
    }

    private void TodoSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && TodoSearch.Text.Length > 0)
        {
            TodoSearch.Clear();
            e.Handled = true;
        }
    }

    /// <summary>解析 ISO 创建串为本地日期;失败(老数据/空串)返回 null。</summary>
    private static DateTime? CreatedOn(string? iso) =>
        DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ? dt.Date : null;

    /// <summary>当周:以周一为一周之始(周日归入前一周),含今天在内整周。</summary>
    private static bool InThisWeek(string? iso)
    {
        var d = CreatedOn(iso);
        if (d == null) return false;
        var today = DateTime.Today;
        var dow = (int)today.DayOfWeek; // 0=周日
        var weekStart = today.AddDays(dow == 0 ? -6 : 1 - dow);
        return d >= weekStart;
    }

    private void TodoAddClick(object sender, RoutedEventArgs e) => AddTodo();

    private void TodoInputKeyDown(object sender, KeyEventArgs e)
    {
        // Shift+Enter 换行:配合回车时按行拆分批量入库(NextTodo"一段话拆多条"的输入面)
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Shift)
        {
            var tb = TodoInput;
            var caret = tb.CaretIndex;
            tb.Text = tb.Text.Insert(caret, "\n");
            tb.CaretIndex = caret + 1;
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter) { AddTodo(); e.Handled = true; return; }
        if (e.Key == Key.Escape && _todoLinkSource != null)
        {
            CancelTodoLink(); e.Handled = true; return;
        }
        // Ctrl+Z 撤销最近一次删除(单删或批量删都整批恢复;NextTodo:改动都有记录可撤销)
        if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control && _lastRemovedTodos.Count > 0)
        {
            foreach (var s in _lastRemovedTodos) _todo.Restore(s);
            _lastRemovedTodos.Clear();
            RefreshTodoList();
            SendEmotion("30");
            e.Handled = true;
        }
    }

    private void AddTodo()
    {
        var text = TodoInput.Text;
        if (text.Trim().Length == 0)
        {
            // 空输入:轻闪提示,不入库
            var a = new DoubleAnimation(1, 0.4, TimeSpan.FromMilliseconds(150)) { AutoReverse = true };
            TodoInput.BeginAnimation(OpacityProperty, a);
            return;
        }
        // 添加附加信息:截止非法拒添(与编辑卡同口径);人员按逗号/顿号拆分
        string? dueIso = null;
        var dueRaw = TodoAddDue.Text.Trim();
        if (dueRaw.Length > 0)
        {
            if (!TodoStore.TryParseDue(dueRaw, DateTime.Now, out var due))
            {
                TodoAddHint.Text = "截止时间格式无法识别";
                return;
            }
            dueIso = due.ToString("o");
        }
        var people = TodoAddPeople.Text.Split(new[] { ',', '，', '、' }, StringSplitOptions.RemoveEmptyEntries);
        // 标签 = 芯片选中集 ∪ 自填框残留文本(回车已收进的不会重复);留空 = 不带标签
        var tags = UnionTags(_addTagSel, TodoAddTags.Text);
        // 多行文本按行拆分(NextTodo "一段话拆成多条待办"的本地轻量版):
        // 粘贴一整段清单 = 一行一条入库,空行自动跳过
        var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        var before = _todo.RawItems.Count;
        if (_todo.AddMany(lines) == 0)
        {
            var a = new DoubleAnimation(1, 0.4, TimeSpan.FromMilliseconds(150)) { AutoReverse = true };
            TodoInput.BeginAnimation(OpacityProperty, a);
            return;
        }
        // 本批每条统一带上截止/人员/标签(多行粘贴共享同一份附加信息);AddMany 追加在尾部
        if (dueIso != null || people.Length > 0 || tags.Count > 0)
            foreach (var t in _todo.RawItems.Skip(before).ToList())
                _todo.Update(t.Id, t.Text, dueIso, people, tags);
        // 用过的标签进常驻区(最近在前):下次添加直接点选
        _store.RememberTodoTags(tags);
        TodoAddDue.Clear(); TodoAddPeople.Clear(); TodoAddHint.Text = "";
        TodoAddTags.Clear(); _addTagSel.Clear(); BuildTagChips(TodoAddTagChips, _addTagSel);
        TodoInput.Clear();
        RefreshTodoList();
        Keyboard.Focus(TodoInput);
    }

    /// <summary>添加区时钟钮:展开截止/人员(随添加生效);收起清空未添加的附加信息,避免隐藏值静默生效。</summary>
    private void TodoAddOptsClick(object sender, RoutedEventArgs e)
    {
        if (_todoAddOpts) ResetTodoAddOpts();
        else
        {
            _todoAddOpts = true;
            TodoAddOpts.Visibility = Visibility.Visible;
            BuildTagChips(TodoAddTagChips, _addTagSel); // 常驻历史可能已变,展开时重建
            if (BtnTodoAddOpts.Template?.FindName("aoi", BtnTodoAddOpts) is TextBlock aoi)
                aoi.Foreground = (Brush)FindResource("Accent");
            BtnTodoAddOpts.ToolTip = "收起截止 / 人员（清空已填内容）";
            if (_mode == Mode.Todo) LayoutTodo();
            Keyboard.Focus(TodoAddDue);
            return;
        }
        if (_mode == Mode.Todo) LayoutTodo();
    }

    private void ResetTodoAddOpts()
    {
        _todoAddOpts = false;
        TodoAddOpts.Visibility = Visibility.Collapsed;
        TodoAddDue.Clear(); TodoAddPeople.Clear(); TodoAddHint.Text = "";
        TodoAddTags.Clear(); _addTagSel.Clear(); BuildTagChips(TodoAddTagChips, _addTagSel);
        if (BtnTodoAddOpts.Template?.FindName("aoi", BtnTodoAddOpts) is TextBlock aoi)
            aoi.Foreground = (Brush)FindResource("TextSub");
        BtnTodoAddOpts.ToolTip = "设置截止时间 / 相关人员（随添加生效）";
    }

    /// <summary>添加区截止快捷芯片:与编辑卡同口径,仅目标输入框不同。</summary>
    private void TodoAddDueQuickClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string tag) return;
        TodoAddDue.Text = DueQuickText(tag);
        TodoAddHint.Text = "";
    }

    // ---------- 待办标签(多选芯片 + 自填;用过的自动常驻) ----------

    /// <summary>选中集 ∪ 自填文本(逗号/顿号拆分、去空白去重):添加/保存生效标签的口径。</summary>
    private static List<string> UnionTags(List<string> sel, string raw)
    {
        var list = sel.ToList();
        foreach (var t in raw.Split(new[] { ',', '，', '、' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var s = t.Trim();
            if (s.Length > 0 && !list.Contains(s)) list.Add(s);
        }
        return list;
    }

    /// <summary>重建标签芯片:选中在前(强调色),其后未选中的常驻历史;
    /// 点芯片体 = 选中/取消,hover 出 ×:已选中 = 取消选择,未选中 = 删除常驻。
    /// 芯片量小(常驻≤12 + 选中),全量重建比增量简单;白盒自测直调 ToggleTagSel/TagChipX。</summary>
    private void BuildTagChips(WrapPanel host, List<string> sel)
    {
        host.Children.Clear();
        foreach (var t in sel.Concat(_store.Config.TodoTagHistory.Where(x => !sel.Contains(x))))
        {
            var on = sel.Contains(t);
            var label = new TextBlock
            {
                Text = t, FontSize = 10, VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource(on ? "Accent" : "TextSub"),
            };
            var x = new TextBlock
            {
                Text = "×", FontSize = 10, Margin = new Thickness(4, 0, 0, 0), Opacity = 0,
                VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand,
                Foreground = (Brush)FindResource("TextSub"),
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(label); row.Children.Add(x);
            var bg = on ? Color.FromArgb(0x1A, 0xC0, 0x45, 0x22) : Color.FromArgb(0x0A, 0, 0, 0);
            var chip = new Border
            {
                CornerRadius = new CornerRadius(6), Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(0, 0, 4, 4), Cursor = Cursors.Hand,
                Background = new SolidColorBrush(bg), BorderThickness = new Thickness(1),
                BorderBrush = on ? (Brush)FindResource("Accent") : (Brush)FindResource("Hairline"),
                Child = row,
                ToolTip = on ? "点击取消选择" : "点击选中；hover × 删除常驻",
            };
            var tag = t;
            chip.MouseLeftButtonUp += (_, _) => ToggleTagSel(host, sel, tag);
            chip.MouseEnter += (_, _) => x.Opacity = 1;
            chip.MouseLeave += (_, _) => x.Opacity = 0;
            // × 先处理并标记 Handled,避免冒泡到芯片体又触发一次选中切换
            x.MouseLeftButtonUp += (_, e) => { e.Handled = true; TagChipX(host, sel, tag); };
            host.Children.Add(chip);
        }
    }

    private void ToggleTagSel(WrapPanel host, List<string> sel, string t)
    {
        if (!sel.Remove(t)) sel.Add(t);
        BuildTagChips(host, sel);
        if (_mode == Mode.Todo) LayoutTodo(); // 芯片换行改变附加行高,窗高跟随
    }

    /// <summary>×:已选中 = 取消选择;未选中常驻 = 移出常驻区(不动待办已带标签,未来再用重新收集)。</summary>
    private void TagChipX(WrapPanel host, List<string> sel, string t)
    {
        if (sel.Contains(t)) sel.Remove(t);
        else _store.ForgetTodoTag(t);
        BuildTagChips(host, sel);
        if (_mode == Mode.Todo) LayoutTodo();
    }

    /// <summary>自填回车:收为选中芯片(逗号分隔多个);添加时框内残留文本也会并集,不丢输入。</summary>
    private void TodoAddTagsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        foreach (var t in UnionTags(new List<string>(), TodoAddTags.Text))
            if (!_addTagSel.Contains(t)) _addTagSel.Add(t);
        TodoAddTags.Clear(); BuildTagChips(TodoAddTagChips, _addTagSel);
        if (_mode == Mode.Todo) LayoutTodo();
        e.Handled = true;
    }

    private void TodoEditTagsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        foreach (var t in UnionTags(new List<string>(), TodoEditTags.Text))
            if (!_editTagSel.Contains(t)) _editTagSel.Add(t);
        TodoEditTags.Clear(); BuildTagChips(TodoEditTagChips, _editTagSel);
        if (_mode == Mode.Todo) LayoutTodo();
        e.Handled = true;
    }

    /// <summary>整行点击:批量模式=选择;连线模式=设/拆前置;否则翻转完成状态——
    /// 关闭未完成条目前必须先选 运维/运营/开发 分类(弹层三选一),已完成的重开直接归位。</summary>
    private void TodoToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not TodoVm vm) return;
        if (_todoBatch)
        {
            vm.IsSelected = !vm.IsSelected;
            UpdateBatchBar();
            UpdateTodoHeader();
            return;
        }
        if (_todoLinkSource != null)
        {
            if (vm.Id == _todoLinkSource.Id) { CancelTodoLink(); return; }
            var src = _todoLinkSource;
            var dependent = _todo.RawItems.FirstOrDefault(t => t.Id == src.Id);
            if (dependent == null) { CancelTodoLink(); return; }
            if (dependent.BlockedBy.Contains(vm.Id))
            {
                // 已存在该依赖:再点一次拆除(toggle 语义,给拆除一个入口)
                _todo.ClearDependency(vm.Id, src.Id);
                RefreshTodoList();
            }
            else if (_todo.SetDependency(vm.Id, src.Id))
            {
                CancelTodoLink(); // 成功后退出模式,失败(成环)则保留模式重选
                RefreshTodoList();
            }
            return;
        }
        if (vm.Done)
        {
            if (_todo.Toggle(vm.Id)) RefreshTodoList();
            return;
        }
        // 关闭前三选一:弹层蒙层拦截列表,选完才真正入库
        _closingTodoId = vm.Id;
        TodoCloseText.Text = vm.Text;
        CloseTagPicker.Visibility = Visibility.Visible;
    }

    /// <summary>分类弹层点选:带分类关闭(Store 层再验一次三选一),开心表情。</summary>
    private void CloseTagPick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string tag || _closingTodoId == null) return;
        var id = _closingTodoId;
        CancelCloseTag();
        if (_todo.Close(id, tag))
        {
            RefreshTodoList();
            SendEmotion("30"); // 开心(又完成一件)
        }
    }

    private void CloseTagCancel(object sender, RoutedEventArgs e) => CancelCloseTag();

    private void CancelCloseTag()
    {
        _closingTodoId = null;
        CloseTagPicker.Visibility = Visibility.Collapsed;
    }

    /// <summary>链接钮:进入/退出连线模式。语义:给本条待办选一个前置(它完成后才能做本条)。</summary>
    private void TodoLinkClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not TodoVm vm) return;
        if (_todoLinkSource?.Id == vm.Id) { CancelTodoLink(); return; }
        _todoLinkSource = vm;
        RefreshTodoList(); // 刷新头部提示文案
    }

    /// <summary>退出连线模式并刷新头部文案。</summary>
    private void CancelTodoLink()
    {
        _todoLinkSource = null;
        RefreshTodoList();
    }

    private void TodoRemoveClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not TodoVm vm) return;
        var snap = _todo.RemoveWithUndo(vm.Id, out _);
        if (snap != null)
        {
            _lastRemovedTodos.Clear();
            _lastRemovedTodos.Add(snap); // 存快照,Ctrl+Z 可恢复(含双向依赖)
            if (_todoLinkSource?.Id == vm.Id) _todoLinkSource = null; // 源被删,退出连线模式
            if (_editingTodoId == vm.Id) CancelTodoEdit(); // 被删条目正在编辑:收起编辑卡
            RefreshTodoList();
            TodoCount.Text = "已删除 · Ctrl+Z 撤销";
            Keyboard.Focus(TodoInput); // 焦点归位输入框,让 Ctrl+Z 能被接住
        }
    }

    // ---------- 批量模式(多选隐藏/恢复/删除) ----------

    /// <summary>批量开关:进入时退出连线/编辑态;退出时清空选择。已隐藏条目仅批量视图可见。</summary>
    private void TodoBatchClick(object sender, RoutedEventArgs e)
    {
        _todoBatch = !_todoBatch;
        if (_todoBatch)
        {
            _todoLinkSource = null; CancelTodoEdit();
            _todoHeat = false; _todoDayFilter = null; // 批量与热力/钻取互斥
            _todoReport = false; // 批量与周报互斥
            UpdateHeatVisual(); UpdateDayBanner(); UpdateReportVisual();
        }
        else foreach (var v in _todoVms) v.IsSelected = false;
        UpdateBatchVisual();
        RefreshTodoList();
    }

    /// <summary>批量视觉:操作栏/新增区/搜索/筛选互斥,头部芯片点亮(ab 遮罩层,不碰模板触发器的背景)。</summary>
    private void UpdateBatchVisual()
    {
        TodoBatchBar.Visibility = _todoBatch && !_todoHeat && !_todoReport ? Visibility.Visible : Visibility.Collapsed;
        TodoAddArea.Visibility = _todoBatch || _todoHeat || _todoReport || _editingTodoId != null ? Visibility.Collapsed : Visibility.Visible;
        TodoSearchRow.Visibility = _todoHeat || _todoReport ? Visibility.Collapsed : Visibility.Visible;
        TodoFilterBar.Visibility = _todoHeat || _todoReport ? Visibility.Collapsed : Visibility.Visible;
        if (BtnTodoBatch.Template?.FindName("ab", BtnTodoBatch) is Border ab)
            ab.Opacity = _todoBatch ? 1 : 0;
        if (BtnTodoBatch.Template?.FindName("bbt", BtnTodoBatch) is TextBlock bbt)
            bbt.Foreground = _todoBatch
                ? new SolidColorBrush(Color.FromRgb(0xF7, 0xF5, 0xEF))
                : (Brush)FindResource("TextSub");
        BtnTodoBatch.ToolTip = _todoBatch ? "退出批量模式" : "批量模式：多选隐藏 / 恢复 / 删除";
        UpdateBatchBar();
    }

    /// <summary>操作栏计数与可用性:隐藏只针对已完成,恢复只针对已隐藏。</summary>
    private void UpdateBatchBar()
    {
        var sel = _todoVms.Where(v => v.IsSelected).ToList();
        TodoSelCount.Text = $"已选 {sel.Count}";
        BtnHideSel.IsEnabled = sel.Any(v => v.Done && !v.Hidden);
        BtnUnhideSel.IsEnabled = sel.Any(v => v.Hidden);
        BtnDeleteSel.IsEnabled = sel.Count > 0;
    }

    /// <summary>全选当前视图(含筛选后的);已全选则再点清空。</summary>
    private void TodoSelectAllClick(object sender, RoutedEventArgs e)
    {
        var visible = CollectionViewSource.GetDefaultView(_todoVms).Cast<TodoVm>().ToList();
        var allSel = visible.Count > 0 && visible.All(v => v.IsSelected);
        foreach (var v in visible) v.IsSelected = !allSel;
        UpdateBatchBar();
        UpdateTodoHeader();
    }

    /// <summary>隐藏所选:只动已完成条目(Store 层也有守卫),隐藏后仍在批量视图的"已隐藏"组可恢复。</summary>
    private void TodoHideSelClick(object sender, RoutedEventArgs e)
    {
        var ids = _todoVms.Where(v => v.IsSelected && v.Done && !v.Hidden).Select(v => v.Id).ToList();
        if (ids.Count == 0) { TodoCount.Text = "只能隐藏已完成的待办"; return; }
        var n = _todo.SetHidden(ids, true);
        foreach (var v in _todoVms.Where(v => ids.Contains(v.Id))) v.IsSelected = false;
        RefreshTodoList();
        TodoCount.Text = $"已隐藏 {n} 条 · 批量模式可恢复";
    }

    /// <summary>恢复所选的已隐藏条目回常规视图。</summary>
    private void TodoUnhideSelClick(object sender, RoutedEventArgs e)
    {
        var ids = _todoVms.Where(v => v.IsSelected && v.Hidden).Select(v => v.Id).ToList();
        if (ids.Count == 0) return;
        var n = _todo.SetHidden(ids, false);
        foreach (var v in _todoVms.Where(v => ids.Contains(v.Id))) v.IsSelected = false;
        RefreshTodoList();
        TodoCount.Text = $"已恢复 {n} 条";
    }

    /// <summary>批量删除:整批快照,Ctrl+Z 一次全部恢复。</summary>
    private void TodoDeleteSelClick(object sender, RoutedEventArgs e)
    {
        var ids = _todoVms.Where(v => v.IsSelected).Select(v => v.Id).ToList();
        if (ids.Count == 0) return;
        _lastRemovedTodos.Clear();
        foreach (var id in ids)
            if (_todo.RemoveWithUndo(id, out _) is { } snap) _lastRemovedTodos.Add(snap);
        if (_todoLinkSource != null && ids.Contains(_todoLinkSource.Id)) _todoLinkSource = null;
        RefreshTodoList();
        TodoCount.Text = $"已删除 {_lastRemovedTodos.Count} 条 · Ctrl+Z 撤销";
        Keyboard.Focus(TodoInput);
    }

    /// <summary>行尾一键隐藏(仅已完成行):隐藏后退出常规视图,「已隐藏」筛选/批量可恢复。</summary>
    private void TodoHideRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not TodoVm vm || !vm.Done || vm.Hidden) return;
        _todo.SetHidden(new[] { vm.Id }, true);
        RefreshTodoList();
        TodoCount.Text = "已隐藏 1 条 · 「已隐藏」筛选 / 批量可恢复";
    }

    /// <summary>行尾一键恢复(仅已隐藏行):回到常规视图。</summary>
    private void TodoUnhideRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not TodoVm vm || !vm.Hidden) return;
        _todo.SetHidden(new[] { vm.Id }, false);
        RefreshTodoList();
        TodoCount.Text = "已恢复 1 条";
    }

    // ---------- 完成热力图(每日/每周/累计;格点击钻取当日列表) ----------

    /// <summary>热力色阶:空槽暖灰,1..4 朱砂由浅入深(与面板主色同族,与分类色不混)。</summary>
    private static readonly Brush[] HeatRamp = CreateHeatRamp();
    private static Brush[] CreateHeatRamp()
    {
        var cs = new[]
        {
            Color.FromArgb(0x2E, 0x98, 0x91, 0x7F),
            Color.FromArgb(0x59, 0xC0, 0x45, 0x22),
            Color.FromArgb(0x8C, 0xC0, 0x45, 0x22),
            Color.FromArgb(0xC4, 0xC0, 0x45, 0x22),
            Color.FromArgb(0xFF, 0xC0, 0x45, 0x22),
        };
        return cs.Select(c => { var b = new SolidColorBrush(c); b.Freeze(); return (Brush)b; }).ToArray();
    }

    /// <summary>色阶阈值:非零计数的 25/50/75 分位(不被个别峰值拉高,稀疏数据也有层次)。</summary>
    private static (int T1, int T2, int T3) HeatThresholds(IEnumerable<int> counts)
    {
        var nz = counts.Where(c => c > 0).OrderBy(c => c).ToArray();
        if (nz.Length == 0) return (1, 2, 3);
        int At(double p) => nz[Math.Min(nz.Length - 1, (int)((nz.Length - 1) * p))];
        var t1 = Math.Max(1, At(0.25));
        var t2 = Math.Max(t1 + 1, At(0.5));
        var t3 = Math.Max(t2 + 1, At(0.75));
        return (t1, t2, t3);
    }

    /// <summary>计数→色阶 0..4(空槽/浅/中/深/满)。</summary>
    private static int HeatLevel(int count, (int T1, int T2, int T3) th)
        => count <= 0 ? 0 : count > th.T3 ? 4 : count > th.T2 ? 3 : count > th.T1 ? 2 : 1;

    /// <summary>热力开关:与列表互斥;进入时退批量/编辑/连线/钻取,先布局再画(要拿真实宽度)。</summary>
    private void TodoHeatClick(object sender, RoutedEventArgs e)
    {
        _todoHeat = !_todoHeat;
        if (_todoHeat)
        {
            if (_todoBatch) { _todoBatch = false; foreach (var v in _todoVms) v.IsSelected = false; }
            _todoLinkSource = null; CancelTodoEdit();
            _todoDayFilter = null;
            _todoReport = false; // 热力与周报互斥
            UpdateReportVisual();
        }
        UpdateBatchVisual(); UpdateHeatVisual(); UpdateDayBanner();
        UpdateLayout();
        RefreshTodoList();
    }

    /// <summary>热力视觉:列表滚动区让位,头部芯片点亮(与批量芯片同套路)。</summary>
    private void UpdateHeatVisual()
    {
        HeatHost.Visibility = _todoHeat ? Visibility.Visible : Visibility.Collapsed;
        TodoScroll.Visibility = _todoHeat || _todoReport ? Visibility.Collapsed : Visibility.Visible;
        if (BtnTodoHeat.Template?.FindName("hab", BtnTodoHeat) is Border hab)
            hab.Opacity = _todoHeat ? 1 : 0;
        if (BtnTodoHeat.Template?.FindName("hbt", BtnTodoHeat) is TextBlock hbt)
            hbt.Foreground = _todoHeat
                ? new SolidColorBrush(Color.FromRgb(0xF7, 0xF5, 0xEF))
                : (Brush)FindResource("TextSub");
        BtnTodoHeat.ToolTip = _todoHeat ? "退出热力图" : "完成热力图：近一年每日 / 每周 / 累计";
    }

    /// <summary>三态芯片:选中态显式同步(代码路径与真实点击同表现)。</summary>
    private void HeatModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string s) return;
        _heatMode = s;
        foreach (var child in HeatModeBar.Children)
            if (child is RadioButton rb) rb.IsChecked = rb.Tag as string == s;
        BuildHeat(true);
    }

    /// <summary>画热力图:近 365 天对齐周一为列始;每日=7×N 格 / 每周=周柱 / 累计=面积曲线;
    /// 月轴标在周一换月的列;数据签名没变不重画。</summary>
    private void BuildHeat(bool force = false)
    {
        if (!_todoHeat) return;
        var byDay = _todo.DoneHistoryByDay();
        var sig = _heatMode + "|" + string.Join(",", byDay.OrderBy(k => k.Key).Select(k => $"{k.Key:yyyyMMdd}:{k.Value.Count}"));
        if (!force && sig == _heatSig) return;
        _heatSig = sig;
        HeatCanvas.MouseMove -= HeatCumMove;
        HeatCanvas.MouseLeave -= HeatCumLeave;
        HeatCanvas.Children.Clear();
        var w = HeatCanvas.ActualWidth;
        if (w <= 0) w = 390;
        var today = DateTime.Today;
        var start = today.AddDays(-364);
        var startA = start.AddDays(-(((int)start.DayOfWeek + 6) % 7)); // 对齐周一
        var weeks = ((today - startA).Days / 7) + 1;
        const double left = 14; // 周几标签列
        var plotW = w - left;
        var step = plotW / weeks;
        var cell = Math.Max(3, step - 1.6);
        var stats = TodoStore.HeatStats(byDay, today);
        var th = HeatThresholds(byDay.Values.Select(v => v.Count));
        HeatStatTotal.Text = stats.Total.ToString();
        HeatStatPeak.Text = stats.Peak.ToString();
        HeatStatActive.Text = stats.ActiveDays.ToString();
        HeatStatCur.Text = $"{stats.CurrentStreak} 天";
        HeatStatLong.Text = $"{stats.LongestStreak} 天";
        HeatLegendBoxes.Children.Clear();
        foreach (var b in HeatRamp)
            HeatLegendBoxes.Children.Add(new Border
            {
                Width = 8, Height = 8, CornerRadius = new CornerRadius(2),
                Background = b, Margin = new Thickness(0, 0, 3, 0),
            });
        HeatLegendHost.Visibility = _heatMode == "Cum" ? Visibility.Collapsed : Visibility.Visible;
        double axisY;
        if (_heatMode == "Day")
        {
            var gridH = 7 * step;
            axisY = gridH + 5;
            HeatPlotHost.Height = axisY + 14;
            HeatCanvas.Height = axisY + 14;
            var wd = new[] { "一", "三", "五" };
            for (var r = 0; r <= 4; r += 2) // 只标周一/三/五三行
                AddHeatText(wd[r / 2], 0, r * step + (cell - 9) / 2, 8);
            for (var wi = 0; wi < weeks; wi++)
                for (var d = 0; d < 7; d++)
                {
                    var day = startA.AddDays(wi * 7 + d);
                    if (day > today) continue;
                    var texts = byDay.TryGetValue(day, out var ls) ? ls : null;
                    var n = texts?.Count ?? 0;
                    var b = new Border
                    {
                        Width = cell, Height = cell, CornerRadius = new CornerRadius(1.5),
                        Background = HeatRamp[HeatLevel(n, th)],
                        ToolTip = n == 0 ? $"{day:yyyy-MM-dd ddd} · 无完成"
                            : $"{day:yyyy-MM-dd ddd} · 完成 {n} 条\n"
                              + string.Join("、", texts!.Take(3)) + (n > 3 ? $" 等 {n} 条" : ""),
                    };
                    Canvas.SetLeft(b, left + wi * step);
                    Canvas.SetTop(b, d * step);
                    if (n > 0)
                    {
                        b.Cursor = Cursors.Hand;
                        b.Tag = day;
                        b.MouseLeftButtonUp += HeatCellClick;
                        b.MouseEnter += (_, _) =>
                        {
                            b.BorderBrush = (Brush)FindResource("Accent");
                            b.BorderThickness = new Thickness(1);
                        };
                        b.MouseLeave += (_, _) => b.BorderThickness = new Thickness(0);
                    }
                    HeatCanvas.Children.Add(b);
                }
            HeatRangeLabel.Text = $"{startA:yyyy-MM-dd} ~ {today:yyyy-MM-dd} · 点色块看当日完成";
        }
        else if (_heatMode == "Week")
        {
            axisY = 66;
            HeatPlotHost.Height = 84;
            HeatCanvas.Height = 84;
            var weekCounts = new int[weeks];
            for (var wi = 0; wi < weeks; wi++)
                for (var d = 0; d < 7; d++)
                {
                    var day = startA.AddDays(wi * 7 + d);
                    if (day > today) break;
                    if (byDay.TryGetValue(day, out var ls)) weekCounts[wi] += ls.Count;
                }
            var wPeak = Math.Max(1, weekCounts.Max());
            var wth = HeatThresholds(weekCounts);
            var baseLine = new System.Windows.Shapes.Rectangle
            { Width = plotW, Height = 1, Fill = (Brush)FindResource("Hairline") };
            Canvas.SetLeft(baseLine, left);
            Canvas.SetTop(baseLine, 62);
            HeatCanvas.Children.Add(baseLine);
            for (var wi = 0; wi < weeks; wi++)
            {
                var c = weekCounts[wi];
                var h = c == 0 ? 2 : 4 + 56.0 * c / wPeak;
                var monday = startA.AddDays(wi * 7);
                var sunday = monday.AddDays(6) > today ? today : monday.AddDays(6);
                var b = new Border
                {
                    Width = cell, Height = h, CornerRadius = new CornerRadius(1.5),
                    Background = HeatRamp[HeatLevel(c, wth)],
                    ToolTip = $"{monday:MM-dd} ~ {sunday:MM-dd} · 完成 {c} 条",
                };
                Canvas.SetLeft(b, left + wi * step);
                Canvas.SetTop(b, 62 - h);
                HeatCanvas.Children.Add(b);
            }
            HeatRangeLabel.Text = "按周聚合（周一为周始）· 柱高 = 当周完成数";
        }
        else
        {
            axisY = 66;
            HeatPlotHost.Height = 84;
            HeatCanvas.Height = 84;
            var prefix = new int[365];
            var run = 0;
            for (var i = 0; i < 365; i++)
            {
                if (byDay.TryGetValue(start.AddDays(i), out var ls)) run += ls.Count;
                prefix[i] = run;
            }
            _heatCumPrefix = prefix;
            _heatStart = start;
            _heatPlotW = plotW;
            var total = Math.Max(1, run);
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(left, 62), true, true);
                for (var i = 0; i < 365; i++)
                    ctx.LineTo(new Point(left + plotW * i / 364.0, 62 - 56.0 * prefix[i] / total), true, false);
                ctx.LineTo(new Point(left + plotW, 62), true, false);
            }
            geo.Freeze();
            HeatCanvas.Children.Add(new System.Windows.Shapes.Path
            {
                Data = geo,
                Fill = HeatRamp[1],
                Stroke = (Brush)FindResource("Accent"),
                StrokeThickness = 1.4,
            });
            var endY = 62 - 56.0 * prefix[364] / total;
            var dot = new System.Windows.Shapes.Ellipse { Width = 5, Height = 5, Fill = (Brush)FindResource("Accent") };
            Canvas.SetLeft(dot, left + plotW - 2.5);
            Canvas.SetTop(dot, endY - 2.5);
            HeatCanvas.Children.Add(dot);
            AddHeatText($"{run} 条", Math.Max(left, left + plotW - 34), Math.Max(0, endY - 15), 9, true);
            _heatGuide = new System.Windows.Shapes.Rectangle
            { Width = 1, Height = 62, Fill = HeatRamp[3], Visibility = Visibility.Collapsed };
            Canvas.SetTop(_heatGuide, 0);
            HeatCanvas.Children.Add(_heatGuide);
            _heatTip = AddHeatText("", 0, 0, 9, true);
            _heatTip.Visibility = Visibility.Collapsed;
            HeatCanvas.MouseMove += HeatCumMove;
            HeatCanvas.MouseLeave += HeatCumLeave;
            HeatRangeLabel.Text = "累计完成曲线 · 移动鼠标读任意一天";
        }
        // 月轴:周一换月的列打标(首列必打)
        var prevMonth = -1;
        for (var wi = 0; wi < weeks; wi++)
        {
            var monday = startA.AddDays(wi * 7);
            if (monday.Month == prevMonth) continue;
            prevMonth = monday.Month;
            var x = left + wi * step;
            if (x > w - 18) continue;
            AddHeatText($"{monday.Month}月", x, axisY, 8.5);
        }
    }

    /// <summary>热力图内文字 helper(月轴/周几/累计读数共用)。</summary>
    private TextBlock AddHeatText(string s, double x, double y, double size, bool accent = false)
    {
        var tb = new TextBlock
        {
            Text = s, FontSize = size,
            Foreground = (Brush)FindResource(accent ? "Accent" : "TextFaint"),
        };
        Canvas.SetLeft(tb, x);
        Canvas.SetTop(tb, y);
        HeatCanvas.Children.Add(tb);
        return tb;
    }

    /// <summary>累计曲线十字读数:鼠标横坐标→天→前缀和,竖线+浮标跟随。</summary>
    private void HeatCumMove(object sender, MouseEventArgs e)
    {
        if (_heatCumPrefix == null || _heatGuide == null || _heatTip == null) return;
        var x = e.GetPosition(HeatCanvas).X;
        var i = Math.Clamp((int)Math.Round((x - 14) / _heatPlotW * 364), 0, 364);
        var px = 14 + _heatPlotW * i / 364.0;
        Canvas.SetLeft(_heatGuide, px);
        _heatGuide.Visibility = Visibility.Visible;
        _heatTip.Text = $"{_heatStart.AddDays(i):yyyy-MM-dd} · 累计 {_heatCumPrefix[i]} 条";
        Canvas.SetLeft(_heatTip, Math.Clamp(px + 6, 0, Math.Max(0, HeatCanvas.ActualWidth - 120)));
        Canvas.SetTop(_heatTip, 0);
        _heatTip.Visibility = Visibility.Visible;
    }

    private void HeatCumLeave(object sender, MouseEventArgs e)
    {
        if (_heatGuide != null) _heatGuide.Visibility = Visibility.Collapsed;
        if (_heatTip != null) _heatTip.Visibility = Visibility.Collapsed;
    }

    /// <summary>热力格点击:钻取当日完成列表(含已隐藏),横幅给返回/清除两个出口。</summary>
    private void HeatCellClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not DateTime day) return;
        _todoDayFilter = day;
        _todoHeat = false;
        _todoFilter = "Done";
        SyncFilterChips();
        UpdateBatchVisual(); UpdateHeatVisual(); UpdateDayBanner();
        RefreshTodoList();
        TodoScroll.ScrollToHome(); // 钻取 = 新列表,滚动归顶
    }

    /// <summary>筛选芯片选中态与 _todoFilter 同步(代码换筛选时RadioButton 不会自动勾)。</summary>
    private void SyncFilterChips()
    {
        foreach (var child in TodoFilterBar.Children)
            if (child is RadioButton rb) rb.IsChecked = rb.Tag as string == _todoFilter;
    }

    /// <summary>横幅返回热力:清钻取回热力视图。</summary>
    private void TodoDayBackClick(object sender, RoutedEventArgs e)
    {
        _todoDayFilter = null;
        _todoHeat = true;
        UpdateBatchVisual(); UpdateHeatVisual(); UpdateDayBanner();
        UpdateLayout();
        RefreshTodoList();
    }

    /// <summary>横幅清除:清钻取回全部列表。</summary>
    private void TodoDayClearClick(object sender, RoutedEventArgs e)
    {
        _todoDayFilter = null;
        _todoFilter = "All";
        SyncFilterChips();
        UpdateDayBanner();
        RefreshTodoList();
        TodoScroll.ScrollToHome(); // 清钻取 = 新列表,滚动归顶
    }

    /// <summary>钻取横幅:只在列表态且有钻取时显示,文案带当日完成数。</summary>
    private void UpdateDayBanner()
    {
        var on = _todoDayFilter != null && !_todoHeat && !_todoBatch && !_todoReport;
        TodoDayBanner.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on)
        {
            var n = _todo.DoneHistoryByDay().TryGetValue(_todoDayFilter!.Value, out var ls) ? ls.Count : 0;
            TodoDayBannerText.Text = $"{_todoDayFilter:yyyy-MM-dd ddd} 完成 {n} 条";
        }
    }

    // ---------- 编辑待办(内容/截止/人员) ----------

    /// <summary>行尾铅笔:开编辑卡回填现有值;截止回填无歧义的完整格式。</summary>
    private void TodoEditClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not TodoVm vm) return;
        var t = _todo.RawItems.FirstOrDefault(x => x.Id == vm.Id);
        if (t == null) return;
        _editingTodoId = t.Id;
        TodoEditText.Text = t.Text;
        TodoEditDue.Text = DateTime.TryParse(t.Due, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var due) ? due.ToString("yyyy-MM-dd HH:mm") : "";
        TodoEditPeople.Text = string.Join(", ", t.People);
        _editTagSel.Clear(); _editTagSel.AddRange(t.Tags);
        TodoEditTags.Clear(); BuildTagChips(TodoEditTagChips, _editTagSel);
        TodoEditHint.Text = "";
        TodoAddArea.Visibility = Visibility.Collapsed;
        TodoEditCard.Visibility = Visibility.Visible;
        if (_mode == Mode.Todo) LayoutTodo();
        Keyboard.Focus(TodoEditText);
        TodoEditText.CaretIndex = TodoEditText.Text.Length;
    }

    /// <summary>保存:空内容/非法截止拒绝并提示;人员按逗号/顿号拆分;改截止会重置提醒(Store 层)。</summary>
    private void TodoEditSave(object sender, RoutedEventArgs e)
    {
        if (_editingTodoId == null) return;
        var text = TodoEditText.Text.Trim();
        if (text.Length == 0) { TodoEditHint.Text = "内容不能为空"; return; }
        string? dueIso = null;
        var dueRaw = TodoEditDue.Text.Trim();
        if (dueRaw.Length > 0)
        {
            if (!TodoStore.TryParseDue(dueRaw, DateTime.Now, out var due))
            {
                TodoEditHint.Text = "截止时间格式无法识别";
                return;
            }
            dueIso = due.ToString("o");
        }
        var people = TodoEditPeople.Text.Split(new[] { ',', '，', '、' }, StringSplitOptions.RemoveEmptyEntries);
        var tags = UnionTags(_editTagSel, TodoEditTags.Text);
        if (_todo.Update(_editingTodoId, text, dueIso, people, tags))
        {
            _store.RememberTodoTags(tags);
            CancelTodoEdit();
            RefreshTodoList();
        }
    }

    private void TodoEditCancel(object sender, RoutedEventArgs e) => CancelTodoEdit();

    private void CancelTodoEdit()
    {
        _editingTodoId = null;
        _editTagSel.Clear(); TodoEditTags.Clear();
        TodoEditCard.Visibility = Visibility.Collapsed;
        if (!_todoBatch) TodoAddArea.Visibility = Visibility.Visible;
        if (_mode == Mode.Todo) LayoutTodo();
    }

    /// <summary>截止快捷芯片:填入常见时刻供微调;"清除"=不设截止(不着色不提醒)。</summary>
    private void TodoDueQuickClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string tag) return;
        TodoEditDue.Text = DueQuickText(tag);
        TodoEditHint.Text = "";
    }

    private static string DueQuickText(string tag) => tag switch
    {
        "today18" => "今天 18:00",
        "tomorrow9" => "明天 09:00",
        "plus1h" => DateTime.Now.AddHours(1).ToString("HH:mm"),
        _ => "",
    };

    // ---------- 到期提醒设置(头部铃铛) ----------

    /// <summary>铃铛:开设置气泡,回显当前提前量(预设三档 + 自定义行按最大整除单位拆解回填)。</summary>
    private void TodoRemindClick(object sender, RoutedEventArgs e)
    {
        var cur = _store.Config.TodoRemindMinutes;
        foreach (var child in RemindOpts.Children)
            if (child is RadioButton rb && rb.Tag is string s && int.TryParse(s, out var m))
                rb.IsChecked = m == cur;
        // 自定义行回显:90 分钟→"90 分钟"、3 天→"3 天",当前值一眼可见可微调
        var factor = cur > 0 ? new[] { 10080, 1440, 60, 1 }.First(f => cur % f == 0) : 60;
        _remindUnitFactor = factor;
        foreach (var child in RemindUnits.Children)
            if (child is RadioButton rb && rb.Tag is string s && int.TryParse(s, out var f))
                rb.IsChecked = f == factor;
        RemindCustomNum.Text = cur > 0 ? (cur / factor).ToString(CultureInfo.InvariantCulture) : "";
        SetRemindHint("");
        RemindPopup.PlacementTarget = BtnTodoRemind;
        RemindPopup.IsOpen = true;
    }

    /// <summary>预设档点击(不提醒/1 小时/1 天/1 周):写入配置(持久化),刷新头部标签。</summary>
    private void RemindOptClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string s || !int.TryParse(s, out var m)) return;
        _store.Config.TodoRemindMinutes = m;
        _store.SaveConfig();
        foreach (var child in RemindOpts.Children)
            if (child is RadioButton rb)
                rb.IsChecked = rb.Tag as string == s;
        UpdateRemindLabel();
        SetRemindHint("");
        RemindPopup.IsOpen = false;
    }

    /// <summary>自定义单位芯片:换单位不清数字,只清旧报错(报错针对上一次组合);
    /// 选中态显式同步(真实点击 WPF 会自动勾,代码路径/回显也走同一handler 保持一致)。</summary>
    private void RemindUnitClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string s || !int.TryParse(s, out var f)) return;
        _remindUnitFactor = f;
        foreach (var child in RemindUnits.Children)
            if (child is RadioButton rb)
                rb.IsChecked = rb.Tag as string == s;
        SetRemindHint("");
    }

    /// <summary>自定义应用:数字×单位折算分钟,Store 层校验 1 分钟~2 周;
    /// 非法留在气泡内红字提示,合法才写配置并收起。</summary>
    private void RemindCustomApply(object sender, RoutedEventArgs e)
    {
        if (!TodoStore.TryParseRemindLead(RemindCustomNum.Text, _remindUnitFactor, out var m, out var err))
        {
            SetRemindHint(err);
            return;
        }
        _store.Config.TodoRemindMinutes = m;
        _store.SaveConfig();
        UpdateRemindLabel();
        SetRemindHint("");
        RemindPopup.IsOpen = false;
    }

    /// <summary>自定义输入框回车 = 点应用(与新增待办同手感)。</summary>
    private void RemindCustomKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        RemindCustomApply(null!, null!);
        e.Handled = true;
    }

    private void SetRemindHint(string s)
    {
        RemindCustomHint.Text = s;
        RemindCustomHint.Visibility = s.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>头部提醒标签:当前提前量一目了然(关闭时弱化);周/天/时/分按最大整除单位呈现。</summary>
    private void UpdateRemindLabel()
    {
        var m = _store.Config.TodoRemindMinutes;
        TodoRemindLabel.Text = TodoStore.FormatLead(m);
        BtnTodoRemind.ToolTip = m <= 0
            ? "到期提醒：已关闭（点击设置）"
            : $"{TodoStore.FormatLead(m)}右下角弹窗提醒（点击设置）";
    }

    // ---------- 周报模式(本周完成汇总 + AI 生成) ----------

    /// <summary>周报开关:与列表/热力/批量互斥;进入时退批量/编辑/连线/钻取(照热力开关套路)。</summary>
    private void TodoReportClick(object sender, RoutedEventArgs e)
    {
        _todoReport = !_todoReport;
        if (_todoReport)
        {
            if (_todoBatch) { _todoBatch = false; foreach (var v in _todoVms) v.IsSelected = false; }
            _todoHeat = false; _todoDayFilter = null;
            _todoLinkSource = null; CancelTodoEdit();
        }
        UpdateBatchVisual(); UpdateHeatVisual(); UpdateDayBanner(); UpdateReportVisual();
        UpdateLayout();
        RefreshTodoList();
    }

    /// <summary>周报视觉:头部芯片点亮(rab 遮罩层);退出时顺手关设置气泡。</summary>
    private void UpdateReportVisual()
    {
        ReportHost.Visibility = _todoReport ? Visibility.Visible : Visibility.Collapsed;
        if (BtnTodoReport.Template?.FindName("rab", BtnTodoReport) is Border rab)
            rab.Opacity = _todoReport ? 1 : 0;
        if (BtnTodoReport.Template?.FindName("rbt", BtnTodoReport) is TextBlock rbt)
            rbt.Foreground = _todoReport
                ? new SolidColorBrush(Color.FromRgb(0xF7, 0xF5, 0xEF))
                : (Brush)FindResource("TextSub");
        BtnTodoReport.ToolTip = _todoReport ? "退出周报" : "周报模式：本周完成汇总 / AI 生成周报";
        if (!_todoReport) AiSetPopup.IsOpen = false;
    }

    /// <summary>画周报:统计 + 按 运维→运营→开发→未分类 分组的完成清单(含已隐藏);
    /// 签名没变不重画;结果区回显本周缓存(若有)。</summary>
    private void BuildReport(bool force = false)
    {
        if (!_todoReport) return;
        var weekStart = TodoStore.WeekStart(DateTime.Today);
        var done = _todo.CompletedInRange(weekStart, weekStart.AddDays(7));
        var sig = $"{weekStart:yyyyMMdd}|{string.Join(",", done.Select(t => t.Id + ":" + (t.DoneAt ?? "")))}";
        if (!force && sig == _reportSig) { UpdateReportResult(weekStart); return; }
        _reportSig = sig;
        ReportStatTotal.Text = done.Count.ToString();
        ReportStatOps.Text = done.Count(t => t.CloseTag == "运维").ToString();
        ReportStatBiz.Text = done.Count(t => t.CloseTag == "运营").ToString();
        ReportStatDev.Text = done.Count(t => t.CloseTag == "开发").ToString();
        ReportRangeLabel.Text = $"{weekStart:MM-dd} ~ {DateTime.Today:MM-dd} · 本周完成清单";
        ReportItems.Children.Clear();
        foreach (var tag in TodoStore.CloseTags.Concat(new[] { "" }))
        {
            var group = done.Where(t => (t.CloseTag ?? "") == tag).ToList();
            if (group.Count == 0) continue;
            ReportItems.Children.Add(new TextBlock
            {
                Text = $"{(tag.Length > 0 ? tag : "未分类")} · {group.Count}",
                FontSize = 10, FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("TextSub"),
                Margin = new Thickness(2, 6, 0, 4),
            });
            foreach (var t in group)
            {
                var when = DateTime.TryParse(t.DoneAt ?? t.Created, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var dt) ? dt.ToString("MM-dd HH:mm") : "";
                var people = t.People.Count > 0 ? " · @" + string.Join(" ", t.People) : "";
                var sp = new StackPanel();
                sp.Children.Add(new TextBlock
                {
                    Text = t.Text, FontSize = 11.5, TextWrapping = TextWrapping.Wrap,
                    Foreground = (Brush)FindResource("TextMain"),
                });
                sp.Children.Add(new TextBlock
                {
                    Text = $"完成于 {when}{people}", FontSize = 9,
                    Foreground = (Brush)FindResource("TextFaint"),
                    Margin = new Thickness(0, 1, 0, 0),
                });
                ReportItems.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(7),
                    Background = new SolidColorBrush(Color.FromArgb(0x0A, 0, 0, 0)),
                    Padding = new Thickness(9, 5, 9, 5),
                    Margin = new Thickness(0, 0, 0, 4),
                    Child = sp,
                });
            }
        }
        ReportEmptyHint.Visibility = done.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateReportResult(weekStart);
    }

    /// <summary>结果区:有本周缓存才显示周报文本与复制钮;生成钮文案随有无结果切换。</summary>
    private void UpdateReportResult(DateTime weekStart)
    {
        var has = _reportCache != null && _reportWeek == weekStart;
        ReportResultHost.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        BtnReportCopy.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        if (has) ReportText.Text = _reportCache!;
        if (BtnReportGen.Template?.FindName("gt", BtnReportGen) is TextBlock gt)
            gt.Text = has ? "重新生成" : "AI 生成周报";
    }

    /// <summary>AI 生成周报:未配 Key 先开设置气泡;生成中禁钮防重复;失败红字留驻,清单仍在。</summary>
    private async void ReportGenClick(object sender, RoutedEventArgs e)
    {
        if (_reportBusy) return;
        var cfg = _store.Config;
        if (cfg.AiApiKey.Trim().Length == 0)
        {
            SetReportHint("请先在设置里填写 API Key", true);
            OpenAiSet();
            return;
        }
        var weekStart = TodoStore.WeekStart(DateTime.Today);
        var done = _todo.CompletedInRange(weekStart, weekStart.AddDays(7));
        if (done.Count == 0) { SetReportHint("本周还没有完成的待办", true); return; }
        _reportBusy = true;
        BtnReportGen.IsEnabled = false;
        SetReportHint("AI 生成中…");
        try
        {
            var (ok, text) = await AiReport.GenerateAsync(cfg.AiEndpoint, cfg.AiModel, cfg.AiApiKey,
                AiReport.BuildPrompt(done, weekStart, DateTime.Now));
            if (ok)
            {
                _reportCache = text; _reportWeek = weekStart;
                SetReportHint("");
                UpdateReportResult(weekStart);
                SendEmotion("30"); // 开心(周报出炉)
                if (_mode == Mode.Todo) LayoutTodo();
            }
            else SetReportHint(text, true);
        }
        catch (Exception ex) { SetReportHint("生成失败：" + ex.Message, true); }
        finally
        {
            _reportBusy = false;
            BtnReportGen.IsEnabled = true;
        }
    }

    /// <summary>复制周报全文(剪贴板被占用不致崩溃,与速记复制同纪律)。</summary>
    private void ReportCopyClick(object sender, RoutedEventArgs e)
    {
        if (ReportText.Text.Length == 0) return;
        try { Clipboard.SetText(ReportText.Text); SetReportHint("已复制周报"); SendEmotion("30"); }
        catch { SetReportHint("剪贴板被占用，稍后再试", true); }
    }

    /// <summary>周报提示行:错误红字/状态灰字;空串隐藏。</summary>
    private void SetReportHint(string s, bool error = false)
    {
        ReportHint.Text = s;
        ReportHint.Foreground = error
            ? new SolidColorBrush(Color.FromRgb(0xAD, 0x2B, 0x2B))
            : (Brush)FindResource("TextSub");
        ReportHint.Visibility = s.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ReportAiSetClick(object sender, RoutedEventArgs e) => OpenAiSet();

    /// <summary>开 AI 设置气泡:回显当前配置(Key 掩码回显);Endpoint/模型预填默认值。</summary>
    private void OpenAiSet()
    {
        var cfg = _store.Config;
        AiSetEndpoint.Text = cfg.AiEndpoint;
        AiSetModel.Text = cfg.AiModel;
        AiSetKey.Password = cfg.AiApiKey;
        AiSetHint.Visibility = Visibility.Collapsed;
        AiSetPopup.PlacementTarget = BtnReportAiSet;
        AiSetPopup.IsOpen = true;
    }

    /// <summary>保存 AI 设置:Endpoint 必须 http(s) 开头、模型非空;Key 允许暂空(生成时再引导)。
    /// 非法拒存红字留驻气泡(与提醒自定义同口径)。</summary>
    private void AiSetSave(object sender, RoutedEventArgs e)
    {
        var ep = AiSetEndpoint.Text.Trim();
        var model = AiSetModel.Text.Trim();
        if (ep.Length == 0 || !(ep.StartsWith("http://") || ep.StartsWith("https://")))
        {
            AiSetHint.Text = "Endpoint 需以 http(s):// 开头";
            AiSetHint.Visibility = Visibility.Visible;
            return;
        }
        if (model.Length == 0)
        {
            AiSetHint.Text = "模型名不能为空";
            AiSetHint.Visibility = Visibility.Visible;
            return;
        }
        var cfg = _store.Config;
        cfg.AiEndpoint = ep;
        cfg.AiModel = model;
        cfg.AiApiKey = AiSetKey.Password.Trim();
        _store.SaveConfig();
        AiSetPopup.IsOpen = false;
        SetReportHint(cfg.AiApiKey.Length == 0 ? "尚未填写 API Key，暂无法生成" : "", true);
    }

    /// <summary>设置气泡内回车 = 点保存(与提醒自定义同手感);Esc 关气泡不收起面板。</summary>
    private void AiSetKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { AiSetPopup.IsOpen = false; e.Handled = true; return; }
        if (e.Key != Key.Enter) return;
        AiSetSave(null!, null!);
        e.Handled = true;
    }

    // ---------- 白盒自测(--todo-uitest 启动参数触发) ----------

    /// <summary>走真实 UI 路径(与用户点击同一批 handler)自测待办依赖功能,
    /// 断言 VM 派生状态与面板文案,结果写 uitest_result.txt。
    /// 比注入式 UI 自动化可靠:不动全局光标/键盘,不受用户在场操作干扰;
    /// 代价是面板会在屏幕上真实闪现片刻。</summary>
    internal void RunTodoUiSelfTest()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, (Action)(() =>
        {
            var pass = 0; var fail = 0;
            var log = new List<string> { $"== todo-uitest {DateTime.Now:HH:mm:ss} ==" };
            void Check(bool ok, string what)
            {
                if (ok) pass++; else fail++;
                log.Add($"{(ok ? "PASS" : "FAIL")}  {what}");
            }
            FrameworkElement Fake(TodoVm v) => new System.Windows.Controls.Button { Tag = v };
            try
            {
                // 上次自测异常中断可能残留测试条目,先清场再取基准(真实数据可能本就有等待项)
                foreach (var t in _todo.RawItems.Where(t => t.Text.StartsWith("UIT-")).ToList())
                    _todo.RemoveWithUndo(t.Id, out _);
                var before = _todo.RawItems.Count;
                var beforeOpen = _todo.RawItems.Count(t => !t.Done);
                var beforeWaiting = _todo.RawItems.Count(t => !t.Done && !TodoStore.IsReady(t, _todo.RawItems));
                var hiddenTip = _todo.HiddenItems.Count > 0 ? $" · 已隐藏 {_todo.HiddenItems.Count}" : "";
                ShowBall(); // 吸边态先唤出(ExpandTodo 仅 Free 态生效)
                ExpandTodo();
                Check(_mode == Mode.Todo && TodoHost.Visibility == Visibility.Visible, "打开待办面板");

                // 1) 多条入库(与回车同路径:AddTodo 读输入框)
                TodoInput.Text = "UIT-A"; AddTodo();
                TodoInput.Text = "UIT-B"; AddTodo();
                var vA = _todoVms.FirstOrDefault(v => v.Text == "UIT-A");
                var vB = _todoVms.FirstOrDefault(v => v.Text == "UIT-B");
                Check(vA != null && vB != null && TodoInput.Text.Length == 0, "添加两条待办,输入框清空");
                var expectedCount = (beforeWaiting > 0
                    ? $"{beforeOpen - beforeWaiting + 2} 项可做 · {beforeWaiting} 项等待"
                    : $"{beforeOpen + 2} 项待办") + hiddenTip;
                Check(TodoCount.Text == expectedCount, $"头部计数刷新({TodoCount.Text})");
                var todoView = CollectionViewSource.GetDefaultView(_todoVms);
                Check(todoView.GroupDescriptions.Count == 1 && vA!.Section == "接下来" && vB!.Section == "接下来",
                      "新待办进入“接下来”分组");

                // 2) 连线模式:链接钮选 UIT-B(给 B 选前置),再点 UIT-A → A 是 B 的前置
                TodoLinkClick(Fake(vB!), null!);
                Check(_todoLinkSource == vB && TodoCount.Text.StartsWith("连线中"), "进入连线模式,头部提示");
                TodoToggleClick(Fake(vA!), null!);
                Check(_todoLinkSource == null, "选定前置后自动退出连线模式");
                vB = _todoVms.First(v => v.Text == "UIT-B");
                vA = _todoVms.First(v => v.Text == "UIT-A");
                Check(vB.IsWaiting && vB.WaitCount == 1 && vB.MetaText == "等待 1 项前置：UIT-A", "被挡条目副文本:等待 1 项前置及在等谁");
                Check(vA.UnlockCount == 1 && vA.MetaText.Contains("完成解锁 1"), "前置条目副文本:完成解锁 1");
                Check(TodoCount.Text.Contains("项可做") && TodoCount.Text.Contains("项等待"), "头部双态计数(N 可做 · N 等待)");
                var dependencyGroups = todoView.Groups?.Cast<CollectionViewGroup>().Select(g => g.Name?.ToString()).ToList() ?? new();
                Check(vA.Section == "接下来" && vB.Section == "等待中"
                      && dependencyGroups.Contains("接下来") && dependencyGroups.Contains("等待中"),
                      "设置前置后自动拆成“接下来/等待中”两组");

                // 3) 关闭前必选分类(运维/运营/开发) → 完成前置解锁依赖条目
                TodoToggleClick(Fake(vA), null!);
                Check(CloseTagPicker.Visibility == Visibility.Visible && _closingTodoId == vA.Id,
                      "关闭前弹出分类三选一");
                CloseTagPick(new System.Windows.Controls.Button { Tag = "开发" }, null!);
                vB = _todoVms.First(v => v.Text == "UIT-B");
                vA = _todoVms.First(v => v.Text == "UIT-A");
                Check(vA.Done && vA.CloseTag == "开发" && !vB.IsWaiting,
                      "带开发分类关闭,依赖条目解锁变可做");
                var doneGroups = todoView.Groups?.Cast<CollectionViewGroup>().Select(g => g.Name?.ToString()).ToList() ?? new();
                Check(vA.Section == "已完成" && vB.Section == "接下来" && doneGroups.Contains("已完成"),
                      "完成前置后自动归入“已完成”,解锁项回到“接下来”");

                // 4) 删除 + 撤销恢复(依赖随快照双向接回)
                TodoRemoveClick(Fake(vB!), null!);
                Check(_lastRemovedTodos.Count == 1 && TodoCount.Text == "已删除 · Ctrl+Z 撤销", "删除后头部提示可撤销");
                if (_todo.Restore(_lastRemovedTodos[0]) != null)
                {
                    _lastRemovedTodos.Clear();
                    RefreshTodoList();
                }
                vB = _todoVms.FirstOrDefault(v => v.Text == "UIT-B");
                Check(vB != null && !vB.IsWaiting && vB.WaitCount == 0, "撤销恢复:条目与依赖状态回来(前置已完成)");

                // 4.5) 编辑:内容 + 截止 + 相关人员(铅笔 → 编辑卡 → 保存)
                TodoEditClick(Fake(vB!), null!);
                Check(TodoEditCard.Visibility == Visibility.Visible && TodoEditText.Text == "UIT-B", "打开编辑卡回填内容");
                TodoEditText.Text = "UIT-B2";
                TodoEditDue.Text = DateTime.Now.AddHours(48).ToString("yyyy-MM-dd HH:mm");
                TodoEditPeople.Text = "UIT-甲, UIT-乙";
                TodoEditSave(null!, null!);
                vB = _todoVms.First(v => v.Text == "UIT-B2");
                Check(TodoEditCard.Visibility == Visibility.Collapsed && vB.HasDue && vB.DueLevel == 1
                      && vB.PeopleText == "@UIT-甲 UIT-乙", "编辑生效:宽裕色阶 + 相关人员");

                // 4.6) 截止色阶与提醒队列(暂关自动巡检,避免测试条目被真实弹窗干扰)
                var leadBak = _store.Config.TodoRemindMinutes;
                _store.Config.TodoRemindMinutes = 0;
                TodoEditClick(Fake(vB!), null!);
                TodoEditDue.Text = DateTime.Now.AddHours(-1).ToString("yyyy-MM-dd HH:mm");
                TodoEditSave(null!, null!);
                vB = _todoVms.First(v => v.Text == "UIT-B2");
                Check(vB.DueLevel == 3 && vB.DueText.StartsWith("逾期"), "已过截止 = 逾期色阶");
                Check(_todo.DueReminders(DateTime.Now, 30).Any(t => t.Id == vB.Id), "逾期未提醒进入提醒队列");
                _todo.MarkReminded(vB.Id);
                Check(_todo.DueReminders(DateTime.Now, 30).All(t => t.Id != vB.Id), "提醒后不重复弹窗");

                // 4.7) 搜索:内容 / 人员 / 分类三路命中
                TodoSearch.Text = "UIT-B2";
                Check(todoView.Cast<TodoVm>().Count() == 1, "搜索内容命中单条");
                TodoSearch.Text = "UIT-甲";
                Check(todoView.Cast<TodoVm>().Count() == 1, "按相关人员搜索命中");
                TodoSearch.Text = "开发";
                Check(todoView.Cast<TodoVm>().Any(v => v.Id == vA.Id), "按关闭分类搜索命中");
                TodoSearch.Clear();

                // 4.8) 批量模式:选择 → 隐藏已完成 → 已隐藏组恢复 → 批量删除整批撤销
                TodoBatchClick(null!, null!);
                Check(_todoBatch && TodoBatchBar.Visibility == Visibility.Visible
                      && TodoAddArea.Visibility == Visibility.Collapsed, "进入批量模式:操作栏登场,新增区让位");
                vA = _todoVms.First(v => v.Text == "UIT-A");
                TodoToggleClick(Fake(vA), null!);
                Check(vA.IsSelected && TodoSelCount.Text == "已选 1", "批量行点击 = 选择");
                TodoHideSelClick(null!, null!);
                Check(_todo.Items.All(t => t.Id != vA.Id) && _todo.HiddenItems.Any(t => t.Id == vA.Id),
                      "已完成条目隐藏退出常规视图");
                var vAh = _todoVms.First(v => v.Id == vA.Id);
                Check(vAh.Hidden && vAh.Section == "已隐藏" && !vAh.IsSelected, "批量视图里归入已隐藏组");
                TodoToggleClick(Fake(vAh), null!);
                TodoUnhideSelClick(null!, null!);
                Check(_todo.Items.Any(t => t.Id == vA.Id) && _todo.HiddenItems.All(t => t.Id != vA.Id),
                      "恢复隐藏回到常规视图");
                vA = _todoVms.First(v => v.Text == "UIT-A");
                vB = _todoVms.First(v => v.Text == "UIT-B2");
                TodoToggleClick(Fake(vA), null!);
                TodoToggleClick(Fake(vB), null!);
                TodoDeleteSelClick(null!, null!);
                Check(_todo.RawItems.All(t => !t.Text.StartsWith("UIT-")) && _lastRemovedTodos.Count == 2,
                      "批量删除两条");
                foreach (var s in _lastRemovedTodos) _todo.Restore(s);
                _lastRemovedTodos.Clear();
                RefreshTodoList();
                Check(_todoVms.Any(v => v.Text == "UIT-A") && _todoVms.Any(v => v.Text == "UIT-B2"),
                      "撤销整批恢复");
                TodoBatchClick(null!, null!);
                Check(!_todoBatch && TodoBatchBar.Visibility == Visibility.Collapsed, "退出批量模式");
                _store.Config.TodoRemindMinutes = leadBak;

                // 4.9) 提醒档位:预设三档(1时/1天/1周) + 自定义(分钟粒度,上限 2 周)
                TodoRemindClick(null!, null!);
                Check(RemindPopup.IsOpen, "打开提醒设置气泡");
                RemindOptClick(new System.Windows.Controls.Button { Tag = "1440" }, null!);
                Check(_store.Config.TodoRemindMinutes == 1440 && TodoRemindLabel.Text == "提前1天",
                      "预设 1 天生效且头部标签换档");
                TodoRemindClick(null!, null!);
                RemindCustomNum.Text = "5";
                RemindUnitClick(new System.Windows.Controls.Button { Tag = "60" }, null!);
                RemindCustomApply(null!, null!);
                Check(_store.Config.TodoRemindMinutes == 300 && TodoRemindLabel.Text == "提前5时",
                      "自定义 5 小时生效");
                TodoRemindClick(null!, null!);
                Check(RemindCustomNum.Text == "5" && _remindUnitFactor == 60, "重开气泡回显自定义值");
                RemindCustomNum.Text = "15";
                RemindUnitClick(new System.Windows.Controls.Button { Tag = "1" }, null!);
                RemindCustomApply(null!, null!);
                Check(_store.Config.TodoRemindMinutes == 15 && TodoRemindLabel.Text == "提前15分",
                      "自定义 15 分钟(最小粒度)");
                TodoRemindClick(null!, null!);
                RemindCustomNum.Text = "3";
                RemindUnitClick(new System.Windows.Controls.Button { Tag = "10080" }, null!);
                RemindCustomApply(null!, null!);
                Check(_store.Config.TodoRemindMinutes == 15 && RemindPopup.IsOpen
                      && RemindCustomHint.Visibility == Visibility.Visible, "3 周超上限被拒,气泡留驻红字提示");
                RemindCustomNum.Text = "2";
                RemindCustomApply(null!, null!);
                Check(_store.Config.TodoRemindMinutes == 20160 && TodoRemindLabel.Text == "提前2周",
                      "边界 2 周允许");
                RemindPopup.IsOpen = false;
                _store.Config.TodoRemindMinutes = leadBak;
                UpdateRemindLabel();

                // 4.10) 行尾一键隐藏/恢复 + 「已隐藏」筛选(发现性入口,不依赖批量模式)
                vA = _todoVms.First(v => v.Text == "UIT-A");
                TodoHideRowClick(new System.Windows.Controls.Button { Tag = vA }, null!);
                Check(_todo.HiddenItems.Any(t => t.Id == vA.Id) && _todoVms.All(v => v.Id != vA.Id),
                      "行尾隐藏:已完成条目退出常规视图");
                TodoFilterClick(new System.Windows.Controls.Button { Tag = "Hidden" }, null!);
                var vAh2 = _todoVms.FirstOrDefault(v => v.Id == vA.Id);
                Check(vAh2 != null && todoView.Cast<TodoVm>().Any(v => v.Id == vA.Id),
                      "已隐藏筛选直接看到隐藏条目");
                TodoUnhideRowClick(new System.Windows.Controls.Button { Tag = vAh2! }, null!);
                Check(_todo.Items.Any(t => t.Id == vA.Id) && todoView.Cast<TodoVm>().All(v => v.Id != vA.Id),
                      "行尾恢复回常规视图(离开已隐藏筛选)");
                TodoFilterClick(new System.Windows.Controls.Button { Tag = "All" }, null!);

                // 4.11) 热力图:三态 + 统计 + 点格钻取当日列表 + 横幅返回
                var ht = _todo.Add("UIT-H1")!;
                _todo.Close(ht.Id, "运维");
                TodoHeatClick(null!, null!);
                Check(_todoHeat && HeatHost.Visibility == Visibility.Visible
                      && TodoScroll.Visibility == Visibility.Collapsed, "热力视图替位列表");
                Check(HeatCanvas.Children.Count > 300, "每日热力铺满年格子");
                Check(HeatStatTotal.Text == _todo.DoneHistoryByDay().Values.Sum(v => v.Count).ToString(),
                      "统计累计与数据层一致");
                HeatModeClick(new System.Windows.Controls.Button { Tag = "Week" }, null!);
                Check(_heatMode == "Week" && HeatCanvas.Children.Count > 40 && HeatCanvas.Children.Count < 300,
                      "每周聚合柱状");
                HeatModeClick(new System.Windows.Controls.Button { Tag = "Cum" }, null!);
                Check(_heatMode == "Cum" && HeatCanvas.Children.OfType<System.Windows.Shapes.Path>().Any(),
                      "累计曲线");
                HeatModeClick(new System.Windows.Controls.Button { Tag = "Day" }, null!);
                HeatCellClick(new System.Windows.Controls.Button { Tag = DateTime.Today }, null!);
                Check(!_todoHeat && _todoDayFilter == DateTime.Today
                      && TodoDayBanner.Visibility == Visibility.Visible
                      && todoView.Cast<TodoVm>().All(v => v.Done), "点色块钻取当日完成列表");
                Check(todoView.Cast<TodoVm>().Any(v => v.Id == ht.Id), "当日列表含今天完成条目");
                TodoDayBackClick(null!, null!);
                Check(_todoHeat && _todoDayFilter == null && TodoDayBanner.Visibility == Visibility.Collapsed,
                      "返回热力清钻取");
                TodoHeatClick(null!, null!);
                Check(!_todoHeat && TodoScroll.Visibility == Visibility.Visible, "退出热力回列表");
                _todo.Remove(ht.Id);
                RefreshTodoList();

                // 4.12) 创建时附加信息:时钟展开截止/人员,非法截止拒添,合法随添加生效
                TodoAddOptsClick(null!, null!);
                Check(TodoAddOpts.Visibility == Visibility.Visible, "展开添加附加信息");
                TodoInput.Text = "UIT-N1";
                TodoAddDue.Text = "abc";
                AddTodo();
                Check(_todo.RawItems.All(t => t.Text != "UIT-N1") && TodoAddHint.Text.Length > 0,
                      "非法截止拒绝添加并提示");
                TodoAddDueQuickClick(new System.Windows.Controls.Button { Tag = "tomorrow9" }, null!);
                Check(TodoAddDue.Text == "明天 09:00", "添加区截止快捷芯片");
                TodoAddDue.Text = "后天 09:00";
                TodoAddPeople.Text = "UIT-甲, UIT-乙";
                AddTodo();
                var vn = _todoVms.FirstOrDefault(v => v.Text == "UIT-N1");
                Check(vn != null && vn.HasDue && vn.DueLevel == 1 && vn.PeopleText == "@UIT-甲 UIT-乙"
                      && TodoAddDue.Text.Length == 0 && TodoAddPeople.Text.Length == 0,
                      "截止/人员随添加生效且添加后清空");
                TodoAddOptsClick(null!, null!);
                Check(!_todoAddOpts && TodoAddOpts.Visibility == Visibility.Collapsed, "收起添加附加信息");
                if (vn != null) { _todo.Remove(vn.Id); RefreshTodoList(); }

                // 4.13) 换筛选窗高回归:已隐藏收缩后回全部必须恢复原高(测量不能落后容器重建一拍)
                for (var i = 0; i < 10; i++) _todo.Add($"UIT-H{i}");
                RefreshTodoList();
                var hAll0 = Height;
                TodoFilterClick(new System.Windows.Controls.RadioButton { Tag = "Hidden" }, null!);
                var hHidden = Height;
                TodoFilterClick(new System.Windows.Controls.RadioButton { Tag = "All" }, null!);
                var hAll1 = Height;
                Check(hHidden < hAll0 - 40 && hAll1 > hAll0 - 24, "已隐藏收缩窗后回全部恢复高度");
                foreach (var t in _todo.RawItems.Where(t => t.Text.StartsWith("UIT-H")).ToList())
                    _todo.Remove(t.Id);
                RefreshTodoList();

                // 4.16) 周报模式:汇总替位列表/与热力互斥/设置气泡往返/未配 Key 引导设置
                var aiBak = (_store.Config.AiEndpoint, _store.Config.AiModel, _store.Config.AiApiKey);
                _store.Config.AiApiKey = "";
                TodoReportClick(null!, null!);
                Check(_todoReport && ReportHost.Visibility == Visibility.Visible
                      && TodoScroll.Visibility == Visibility.Collapsed
                      && TodoSearchRow.Visibility == Visibility.Collapsed,
                      "周报视图替位列表(搜索/筛选让位)");
                var wsBak = TodoStore.WeekStart(DateTime.Today);
                Check(ReportStatTotal.Text == _todo.CompletedInRange(wsBak, wsBak.AddDays(7)).Count.ToString()
                      && ReportItems.Children.Count > 0, "周报统计与数据层一致且清单非空");
                Check(TodoCount.Text.StartsWith("本周完成"), "头部计数换周报口径");
                TodoHeatClick(null!, null!);
                Check(!_todoReport && _todoHeat && ReportHost.Visibility == Visibility.Collapsed,
                      "热力与周报互斥");
                TodoReportClick(null!, null!);
                Check(_todoReport && !_todoHeat, "回周报退热力");
                ReportGenClick(null!, null!);
                Check(AiSetPopup.IsOpen && ReportHint.Visibility == Visibility.Visible,
                      "未配 Key 生成引导到设置气泡");
                AiSetEndpoint.Text = "ftp://bad";
                AiSetSave(null!, null!);
                Check(AiSetPopup.IsOpen && AiSetHint.Visibility == Visibility.Visible,
                      "非法 Endpoint 拒存留驻气泡");
                AiSetEndpoint.Text = "https://example.test/v1";
                AiSetModel.Text = "test-model";
                AiSetKey.Password = "UIT-KEY";
                AiSetSave(null!, null!);
                Check(!AiSetPopup.IsOpen && _store.Config.AiApiKey == "UIT-KEY"
                      && _store.Config.AiModel == "test-model", "AI 设置保存到配置");
                TodoReportClick(null!, null!);
                Check(!_todoReport && TodoScroll.Visibility == Visibility.Visible, "退出周报回列表");
                (_store.Config.AiEndpoint, _store.Config.AiModel, _store.Config.AiApiKey) = aiBak;
                _store.SaveConfig();

                // 4.17) 标签:自填回车收芯片/点选随添加/× 删常驻/编辑卡改标签/搜索命中/收起复位
                var tagBak = _store.Config.TodoTagHistory.ToList();
                _store.Config.TodoTagHistory.Clear();
                if (!_todoAddOpts) TodoAddOptsClick(null!, null!);
                // 手工构造的键盘事件必须挂 RoutedEvent,否则 handler 里置 Handled 抛 InvalidOperationException
                KeyEventArgs Enter() => new(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this), 0, Key.Enter)
                    { RoutedEvent = Keyboard.KeyDownEvent };
                TodoAddTags.Text = "UIT-tagA, UIT-tagB";
                TodoAddTagsKeyDown(null!, Enter());
                Check(_addTagSel.Count == 2 && TodoAddTags.Text.Length == 0
                      && TodoAddTagChips.Children.Count == 2, "自填回车收为选中芯片(逗号拆多个)");
                TodoInput.Text = "UIT-T1"; AddTodo();
                Check(_todo.RawItems.First(t => t.Text == "UIT-T1").Tags.SequenceEqual(new[] { "UIT-tagA", "UIT-tagB" })
                      && _store.Config.TodoTagHistory[0] == "UIT-tagA"
                      && _todoVms.First(v => v.Text == "UIT-T1").HasTags,
                      "标签随添加生效并进常驻区(行内芯片展示)");
                ToggleTagSel(TodoAddTagChips, _addTagSel, "UIT-tagB");
                TodoInput.Text = "UIT-T2"; AddTodo();
                Check(_todo.RawItems.First(t => t.Text == "UIT-T2").Tags.SequenceEqual(new[] { "UIT-tagB" })
                      && _store.Config.TodoTagHistory[0] == "UIT-tagB", "常驻芯片点选随添加生效(最近使用插队)");
                TodoSearch.Text = "UIT-tagA";
                Check(todoView.Cast<TodoVm>().Any() && todoView.Cast<TodoVm>().All(v => v.Text == "UIT-T1"),
                      "搜索命中标签");
                TodoSearch.Text = "";
                TagChipX(TodoAddTagChips, _addTagSel, "UIT-tagA");
                Check(!_store.Config.TodoTagHistory.Contains("UIT-tagA")
                      && _todo.RawItems.First(t => t.Text == "UIT-T1").Tags.Contains("UIT-tagA"),
                      "× 删常驻不动待办已带标签");
                ToggleTagSel(TodoAddTagChips, _addTagSel, "UIT-tagB");
                TagChipX(TodoAddTagChips, _addTagSel, "UIT-tagB");
                Check(_addTagSel.Count == 0 && _store.Config.TodoTagHistory.Contains("UIT-tagB"),
                      "已选中芯片的 × = 取消选择(不删常驻)");
                TodoInput.Text = "UIT-T3"; TodoAddTags.Text = "UIT-tagA"; AddTodo();
                Check(_store.Config.TodoTagHistory[0] == "UIT-tagA", "删除后再用重新收集常驻");
                var vmT1 = _todoVms.First(v => v.Text == "UIT-T1");
                TodoEditClick(Fake(vmT1), null!);
                Check(_editTagSel.SequenceEqual(new[] { "UIT-tagA", "UIT-tagB" })
                      && TodoEditTagChips.Children.Count >= 2, "编辑卡回填已有标签");
                ToggleTagSel(TodoEditTagChips, _editTagSel, "UIT-tagA");
                TodoEditTags.Text = "UIT-tagC";
                TodoEditTagsKeyDown(null!, Enter());
                TodoEditSave(null!, null!);
                Check(_todo.RawItems.First(t => t.Text == "UIT-T1").Tags.SequenceEqual(new[] { "UIT-tagB", "UIT-tagC" })
                      && _store.Config.TodoTagHistory[0] == "UIT-tagB"
                      && _store.Config.TodoTagHistory.Contains("UIT-tagC"), "编辑卡改标签生效且新标签进常驻");
                ToggleTagSel(TodoAddTagChips, _addTagSel, "UIT-tagB");
                TodoAddTags.Text = "残留";
                TodoAddOptsClick(null!, null!); // 收起
                Check(_addTagSel.Count == 0 && TodoAddTags.Text.Length == 0, "收起清空标签选中与自填");
                foreach (var txt in new[] { "UIT-T1", "UIT-T2", "UIT-T3" })
                    TodoRemoveClick(Fake(_todoVms.First(v => v.Text == txt)), null!);
                _lastRemovedTodos.Clear();
                _store.Config.TodoTagHistory.Clear();
                _store.Config.TodoTagHistory.AddRange(tagBak);
                _store.SaveConfig();
                Check(!_todo.RawItems.Any(t => t.Text.StartsWith("UIT-T")), "标签测试条目清场");

                // 5) 清场:两条都删,回到自测前状态
                vA = _todoVms.First(v => v.Text == "UIT-A");
                vB = _todoVms.First(v => v.Text == "UIT-B2");
                TodoRemoveClick(Fake(vA!), null!);
                TodoRemoveClick(Fake(vB!), null!);
                var clean = !_todo.RawItems.Any(t => t.Text.StartsWith("UIT-"));
                Check(clean && _todo.RawItems.Count == before, "清理测试条目,数据还原");

                // 6) 重叠回归:高面板 + 球在屏幕中央时,上下都放不下完整面板,必须压缩而非压球。
                TodoInput.Text = string.Join("\n", Enumerable.Range(0, 12).Select(i => $"UIT-L{i}"));
                AddTodo();
                var oldCx = _cx; var oldCy = _cy;
                _cx = WorkArea.Left + WorkArea.Width / 2;
                _cy = WorkArea.Top + WorkArea.Height / 2;
                LayoutTodo();
                UpdateLayout();
                var ballRect = new Rect(_cx - BallSz / 2, _cy - BallSz / 2, BallSz, BallSz);
                var panelRect = new Rect(Left + TodoHost.Margin.Left, Top + TodoHost.Margin.Top,
                    TodoHost.Width, TodoHost.Height);
                Check(!ballRect.IntersectsWith(panelRect), "高面板在屏幕中央展开也不与小球重叠");
                Check(panelRect.Top >= WorkArea.Top + 1 && panelRect.Bottom <= WorkArea.Bottom - 1,
                      "压缩后的面板仍完整位于工作区内");
                foreach (var t in _todo.RawItems.Where(t => t.Text.StartsWith("UIT-L")).ToList())
                    _todo.RemoveWithUndo(t.Id, out _);
                _cx = oldCx; _cy = oldCy;
                RefreshTodoList();
                Check(!_todo.RawItems.Any(t => t.Text.StartsWith("UIT-")) && _todo.RawItems.Count == before,
                      "布局压力测试后数据还原");

                // 4.14) 贴边球展开环形:环窗口必须完整夹在工作区内(吸边唤出后球离边仅 10px)
                CollapseTodo(false);
                var oldCx2 = _cx; var oldCy2 = _cy;
                _cx = WorkArea.Right - BallSz / 2; _cy = WorkArea.Top + WorkArea.Height / 2;
                ExpandRadial();
                Check(Left >= WorkArea.Left - 0.5 && Top >= WorkArea.Top - 0.5
                      && Left + Width <= WorkArea.Right + 0.5 && Top + Height <= WorkArea.Bottom + 0.5,
                      "贴边球环形窗口完整在工作区内");
                CollapseRadial(false);
                _cx = oldCx2; _cy = oldCy2;

                // 4.15) 快捷回复编辑卡:铅笔唤出 → 空/同文拒改 → 保存生效 → 取消复位 → 删编辑中条目联动收起
                CollapseTodo(false);
                ExpandQuick();
                QuickInput.Text = "UIT-Q原句";
                AddQuick();
                var qvm = _quickVms.First(v => v.Text == "UIT-Q原句");
                QuickEditClick(new System.Windows.Controls.Button { Tag = qvm }, null!);
                Check(QuickEditCard.Visibility == Visibility.Visible && QuickAddArea.Visibility == Visibility.Collapsed
                      && QuickEditText.Text == "UIT-Q原句", "快捷铅笔唤出编辑卡(新增区让位)");
                QuickEditText.Text = "   ";
                QuickEditSave(null!, null!);
                Check(_quick.Items.First(x => x.Id == qvm.Id).Text == "UIT-Q原句" && QuickEditHint.Text.Length > 0,
                      "快捷空内容拒改");
                QuickEditText.Text = "UIT-Q另一条";
                _quick.Add("UIT-Q另一条");
                RefreshQuickList();
                QuickEditSave(null!, null!);
                Check(_quick.Items.First(x => x.Id == qvm.Id).Text == "UIT-Q原句", "快捷同文拒改");
                QuickEditText.Text = "UIT-Q改句";
                QuickEditSave(null!, null!);
                Check(_quick.Items.First(x => x.Id == qvm.Id).Text == "UIT-Q改句"
                      && QuickEditCard.Visibility == Visibility.Collapsed && QuickAddArea.Visibility == Visibility.Visible,
                      "快捷保存生效且编辑卡复位");
                var qvm2 = _quickVms.First(v => v.Text == "UIT-Q改句");
                QuickEditClick(new System.Windows.Controls.Button { Tag = qvm2 }, null!);
                QuickEditCancel(null!, null!);
                Check(_quick.Items.First(x => x.Id == qvm.Id).Text == "UIT-Q改句" && _editingQuickId == null,
                      "快捷取消不改内容");
                QuickEditClick(new System.Windows.Controls.Button { Tag = qvm2 }, null!);
                QuickRemoveClick(new System.Windows.Controls.Button { Tag = qvm2 }, null!);
                Check(_editingQuickId == null && QuickEditCard.Visibility == Visibility.Collapsed,
                      "删除编辑中的快捷条目联动收起编辑卡");
                foreach (var q in _quick.Items.Where(x => x.Text.StartsWith("UIT-Q")).ToList()) _quick.Remove(q.Id);
                RefreshQuickList();
                CollapseQuick(false);

                ExpandTodo(); // 回 Todo 态再走统一收尾(下方 CollapseTodo 有模式守卫)
                CollapseTodo(true);
                Check(_mode == Mode.Free, "收起面板");
            }
            catch (Exception ex)
            {
                fail++;
                log.Add($"FAIL  异常: {ex}");
            }
            log.Add($"== RESULT: {(fail == 0 ? "PASS" : "FAIL")} {pass}/{pass + fail} ==");
            try
            {
                File.WriteAllText(Path.Combine(RecordStore.DefaultDataDir, "uitest_result.txt"),
                    string.Join("\n", log) + "\n");
            }
            catch { }
        }));
    }

    // ---------- 截图 ----------

    private static readonly string[] ImageExts = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff" };

    /// <summary>截图诊断日志(exe 同目录 web.log,与 WebView2 诊断共用;SnipWindow 也用它)。</summary>
    internal static void LogShot(string msg)
    {
        try { File.AppendAllText(WebLogPath, $"{DateTime.Now:HH:mm:ss.fff} [shot] {msg}\n"); } catch { }
    }

    /// <summary>全局 Ctrl+V:剪贴板有图片(位图或图片文件)且焦点在某行内时,把图粘成该行的截图。</summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        // 剪贴板查询裹异常:剪贴板被其他进程独占时 Contains* 抛 COMException,
        // 不捕获会打断所有按键(含普通输入)
        var clipHasImage = false;
        try { clipHasImage = !Clipboard.ContainsText() && (Clipboard.ContainsImage() || Clipboard.ContainsFileDropList()); }
        catch { /* 按无图处理,走默认粘贴 */ }
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control
            && clipHasImage
            && FindRowVm(Keyboard.FocusedElement as DependencyObject ?? this) is { } vm)
        {
            PasteShotTo(vm);
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    /// <summary>从剪贴板收集图片:位图(截屏工具复制)或图片文件(资源管理器复制);统一编码为 PNG 字节。</summary>
    private List<byte[]> CollectClipboardImages()
    {
        var list = new List<byte[]>();
        try
        {
            if (Clipboard.ContainsImage() && Clipboard.GetImage() is BitmapSource src)
            {
                list.Add(EncodePng(src));
            }
            else if (Clipboard.ContainsFileDropList())
            {
                foreach (var f in Clipboard.GetFileDropList().Cast<string>())
                    if (TryReadImageFile(f, out var png)) list.Add(png);
            }
        }
        catch (Exception ex) { LogShot("剪贴板读取失败: " + ex.Message); }
        return list;
    }

    private static byte[] EncodePng(BitmapSource src)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    private static bool TryReadImageFile(string file, out byte[] png)
    {
        png = Array.Empty<byte>();
        try
        {
            if (!ImageExts.Contains(Path.GetExtension(file).ToLowerInvariant())) return false;
            var img = BitmapFrame.Create(new Uri(file), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            png = EncodePng(img);
            return png.Length > 0;
        }
        catch (Exception ex) { LogShot($"读取图片文件失败 {file}: {ex.Message}"); return false; }
    }

    /// <summary>把图片作为截图追加到指定记录(仅 Ctrl+V 粘贴剪贴板场景)。</summary>
    private void PasteShotTo(RecordViewModel vm)
    {
        var added = 0;
        foreach (var png in CollectClipboardImages())
            if (_store.AddScreenshot(vm.Id, png) != null) added++;
        LogShot($"粘贴完成: 成功{added}张");
        if (added > 0)
        {
            vm.SyncShots();
            SendEmotion("30"); // 开心(收到截图)
            _ = Task.Delay(1500).ContinueWith(_ =>
                Dispatcher.Invoke(() => SendEmotion(_store.RunningRecord != null ? "22" : "02")));
        }
    }

    // 截图流程进行中:此刻主窗被主动藏起会触发 Deactivated,须防误判为用户点走而连锁收起面板
    private bool _shotBusy;

    /// <summary>相机按钮:藏起球和面板后弹全屏框选层,拖动选区即截图(Esc/右键取消)。</summary>
    private async void ShotClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not RecordViewModel vm) return;
        _shotBusy = true;
        try
        {
            LogShot("相机点击: 进入框选截图");
            // 先把球和面板从屏幕上藏掉,避免被截进画面;等一帧重绘
            Visibility = Visibility.Collapsed;
            await Task.Delay(250);
            // 不能用 ShowDialog:框选层抓屏前会先 Hide 自己,
            // 而模态窗口一旦 Hide,ShowDialog 会提前返回拿到空结果。
            // 改用 Show + Closed 事件异步等待真正的完成时机。
            var snip = new SnipWindow();
            var done = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            snip.Closed += (_, _) => done.TrySetResult(snip.Result);
            snip.Show();
            var png = await done.Task;
            LogShot($"框选结束: {(png == null ? "取消" : $"{png.Length} 字节")}");
            if (png is { Length: > 0 } && _store.AddScreenshot(vm.Id, png) != null)
            {
                vm.SyncShots();
                SendEmotion("30"); // 开心(收到截图)
                _ = Task.Delay(1500).ContinueWith(_ =>
                    Dispatcher.Invoke(() => SendEmotion(_store.RunningRecord != null ? "22" : "02")));
            }
        }
        catch (Exception ex) { LogShot("截图异常: " + ex); }
        finally { _shotBusy = false; Visibility = Visibility.Visible; }
    }

    private void ShotRemoveClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not ScreenshotVm shot) return;
        var vm = FindRowVm(fe);
        if (vm == null) return;
        if (_store.DeleteScreenshot(vm.Id, shot.Id)) vm.SyncShots();
    }

    private void ShotOpenClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not ScreenshotVm shot) return;
        try
        {
            if (!File.Exists(shot.FullPath))
            {
                LogShot("打开截图失败,文件不存在: " + shot.FullPath);
                return;
            }
            // 内置查看器:不依赖系统图片关联(本机"照片"应用注册损坏时
            // Process.Start 会抛"没有关联程序",原先空 catch 吞掉即点击无反应)
            new ShotViewer(shot.FullPath, shot.Tip) { Owner = this }.Show();
        }
        catch (Exception ex) { LogShot("打开截图异常: " + ex); }
    }

    private RecordViewModel? FindRowVm(DependencyObject start)
    {
        DependencyObject? d = start;
        while (d != null)
        {
            if (d is FrameworkElement f && f.DataContext is RecordViewModel vm) return vm;
            d = System.Windows.Media.VisualTreeHelper.GetParent(d);
        }
        return null;
    }

    // ---------- 搜索 ----------

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        _searchQuery = InSearch.Text.Trim();
        BtnClear.Visibility = _searchQuery.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshList();
    }

    private void SearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { InSearch.Clear(); e.Handled = true; }
    }

    private void ClearSearchClick(object sender, RoutedEventArgs e)
    {
        InSearch.Clear();
        Keyboard.Focus(InSearch);
    }

    private void CollapseClick(object sender, RoutedEventArgs e) => CollapsePanel(true);
}

/// <summary>行视图模型:只承载展示态,真实数据在 RecordStore。</summary>
public sealed class RecordViewModel : INotifyPropertyChanged
{
    private readonly RecordStore _store;
    private WorkRecord _r;
    private DispatcherTimer? _confirmReset;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public RecordViewModel(WorkRecord r, RecordStore store) { _r = r; _store = store; SyncTags(); SyncShots(); }

    public override string ToString() => $"{Project} · {User}"; // 供 UIA/无障碍命名

    public string Id => _r.Id;
    public string Project => _r.Project;
    public string User => _r.User;

    /// <summary>短语标签列表(与 _r.Tags 同步的展示副本)。</summary>
    public ObservableCollection<string> Tags { get; } = new();

    /// <summary>提交一个标签(去空白/去重)并刷新展示副本。</summary>
    public void AddTag(string tag)
    {
        if (_store.AddTag(_r.Id, tag)) SyncTags();
    }

    public void RemoveTag(string tag)
    {
        if (_store.RemoveTag(_r.Id, tag)) SyncTags();
    }

    private void SyncTags()
    {
        Tags.Clear();
        foreach (var t in _r.Tags) Tags.Add(t);
    }

    /// <summary>自由文字备注(可多行),经绑定实时写库。</summary>
    public string Note
    {
        get => _r.Note ?? "";
        set
        {
            var v = value ?? "";
            if ((_r.Note ?? "") == v) return;
            _store.UpdateNote(_r.Id, v); // 防抖落盘在 store 内
            Raise(nameof(Note));
        }
    }

    /// <summary>截图缩略图列表(与 _r.Screenshots 同步的展示副本)。</summary>
    public ObservableCollection<ScreenshotVm> Shots { get; } = new();

    private string _shotsKey = " "; // 上次同步的引用序列(初始不等于任何合法值,强制首刷)

    public void SyncShots()
    {
        // 脏检查:引用序列(文件名)未变就跳过——RefreshList 每次全行 Rebind,
        // 搜索打字时若无条件重建,UI 线程会重复解码全部缩略图造成卡顿
        var key = string.Join('\n', _r.Screenshots.Select(x => x.File));
        if (key == _shotsKey) return;
        _shotsKey = key;
        Shots.Clear();
        foreach (var s in _r.Screenshots) Shots.Add(new ScreenshotVm(s, _store.ShotPath(_r, s)));
    }

    public bool IsRunning => _r.RunningSession != null;

    public string DurationText { get; private set; } = "0:00";

    public string MetaText { get; private set; } = "";

    public bool ConfirmDelete
    {
        get => _confirmReset != null;
        set
        {
            if (value)
            {
                _confirmReset = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                _confirmReset.Tick += (_, _) => { _confirmReset!.Stop(); _confirmReset = null; Raise(nameof(ConfirmDelete)); };
                _confirmReset.Start();
            }
            else
            {
                _confirmReset?.Stop();
                _confirmReset = null;
            }
            Raise(nameof(ConfirmDelete));
        }
    }

    /// <summary>外部数据变化(如排序、重开)后重挂到新的记录实例。</summary>
    public void Rebind(WorkRecord r) { _r = r; RefreshStats(DateTime.Now); SyncTags(); SyncShots(); Raise(nameof(Project)); Raise(nameof(User)); Raise(nameof(Note)); }

    public void RefreshStats(DateTime now)
    {
        var d = MainWindow.FmtHms(_r.TotalSeconds(now));
        if (d != DurationText) { DurationText = d; Raise(nameof(DurationText)); }

        var n = _r.Sessions.Count;
        var last = _r.LastActivityTime;
        var when = last.Date == DateTime.Today ? $"今天 {last:HH:mm}"
                 : last.Date == DateTime.Today.AddDays(-1) ? $"昨天 {last:HH:mm}"
                 : $"{last:MM-dd HH:mm}";
        var meta = n == 0 ? $"创建于 {(_r.CreatedTime.Date == DateTime.Today ? "今天" : _r.CreatedTime.ToString("MM-dd"))}"
                          : $"{n} 段 · 最近 {when}";
        if (meta != MetaText) { MetaText = meta; Raise(nameof(MetaText)); }

        var run = IsRunning;
        if (_lastRun != run) { _lastRun = run; Raise(nameof(IsRunning)); }
    }

    private bool _lastRun;
}

/// <summary>待办展示项(完成状态参与模板触发器;Created 供筛选)。
/// 依赖派生(NextTodo):IsWaiting=等待前置,WaitCount=未完成前置数,
/// UnlockCount=完成本条能解锁几项;MetaText 把三者与创建时间合并为一条副文本。
/// 截止/人员/分类:DueLevel 色阶(0无/1宽裕/2临近/3逾期)驱动左色条与徽章;
/// 批量模式:BatchMode 切换行模板,IsSelected 是唯一可变字段(INPC 驱动选中态)。</summary>
public sealed class TodoVm : INotifyPropertyChanged
{
    public string Id { get; }
    public string Text { get; }
    public bool Done { get; }
    public bool IsWaiting { get; }
    public int WaitCount { get; }
    /// <summary>等待项的"在等谁"提示(含开头冒号):如":任务A、任务B…"。</summary>
    public string BlockerHint { get; }
    public int UnlockCount { get; }
    public string Created { get; }
    public string CreatedText { get; }
    /// <summary>截止徽章文本(含逾期前缀/剩余时间);空=未设截止。</summary>
    public string DueText { get; }
    /// <summary>截止色阶:0=无,1=宽裕(&gt;24h),2=临近(≤24h),3=逾期。</summary>
    public int DueLevel { get; }
    public bool HasDue => DueLevel > 0;
    /// <summary>相关人员展示文本:"@张三 李四";空=未设。</summary>
    public string PeopleText { get; }
    public bool HasPeople => PeopleText.Length > 0;
    /// <summary>短语标签(行内只读芯片展示);空=不带。</summary>
    public IReadOnlyList<string> Tags { get; }
    /// <summary>标签搜索文本(空格连接,与内容/人员/分类并列参与搜索)。</summary>
    public string TagsText { get; }
    public bool HasTags => Tags.Count > 0;
    /// <summary>关闭分类(运维/运营/开发);空=尚未关闭过。</summary>
    public string CloseTag { get; }
    public bool HasTag => CloseTag.Length > 0;
    public bool Hidden { get; }
    public bool BatchMode { get; }
    /// <summary>完成时刻 ISO(当日钻取筛选按它归日);未完成/老数据可能为 null。</summary>
    public string? DoneAt { get; }
    /// <summary>NextTodo 式分段视图:先聚焦现在能做,等待/完成/已隐藏各自成组。</summary>
    public string Section => Hidden ? "已隐藏" : Done ? "已完成" : IsWaiting ? "等待中" : "接下来";
    public string MetaText { get; }
    /// <summary>刷新签名:任一影响展示的字段变化即就地替换 VM(选中态除外,替换时搬运)。</summary>
    public string Sig => $"{Text}|{Done}|{IsWaiting}|{MetaText}|{DueText}|{DueLevel}|{PeopleText}|{CloseTag}|{Hidden}|{BatchMode}|{DoneAt}|{TagsText}";

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;

    public TodoVm(string id, string text, bool done, bool isWaiting, int waitCount,
        string blockerHint, int unlockCount, string created,
        string dueText, int dueLevel, string peopleText, string closeTag, bool hidden, bool batchMode,
        string? doneAt = null, IEnumerable<string>? tags = null)
    {
        Id = id; Text = text; Done = done; Created = created; DoneAt = doneAt;
        Tags = (tags ?? Enumerable.Empty<string>()).ToList();
        TagsText = string.Join(" ", Tags);
        IsWaiting = isWaiting; WaitCount = waitCount; BlockerHint = blockerHint;
        UnlockCount = unlockCount;
        CreatedText = FormatCreated(created);
        // 已完成行副文本记完成时刻(钻取当日列表时不误读成创建时间);老数据无 DoneAt 回退创建
        MetaText = Done ? $"完成于 {FormatCreated(doneAt ?? created)}"
                 : IsWaiting ? $"等待 {WaitCount} 项前置{BlockerHint}"
                 : UnlockCount > 0 ? $"{CreatedText} · 完成解锁 {UnlockCount}"
                 : CreatedText;
        DueText = dueText; DueLevel = dueLevel;
        PeopleText = peopleText; CloseTag = closeTag;
        Hidden = hidden; BatchMode = batchMode;
    }

    /// <summary>人类友好格式:今天/昨天带时刻,同年只记月日,往年缩略年份。</summary>
    private static string FormatCreated(string? iso)
    {
        if (!DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) return "";
        var today = DateTime.Today;
        if (dt.Date == today) return $"今天 {dt:HH:mm}";
        if (dt.Date == today.AddDays(-1)) return $"昨天 {dt:HH:mm}";
        return dt.Year == today.Year ? dt.ToString("MM-dd HH:mm") : dt.ToString("yy-MM-dd");
    }
}

/// <summary>快捷回复展示项:文本条目或图片条目(缩略图小尺寸解码)。</summary>
public sealed class QuickReplyVm
{
    public string Id { get; }
    public string Text { get; }       // 文本原文或图片标题(搜索与图旁小字)
    public string? ImagePath { get; } // 图片条目:完整文件路径;文本条目为 null
    public ImageSource? Thumb { get; }
    public bool IsImage => ImagePath != null;
    public string Sig => $"{Text}|{ImagePath}";

    public QuickReplyVm(string id, string text, string? imagePath = null)
    {
        Id = id;
        Text = text;
        ImagePath = imagePath;
        if (imagePath != null)
        {
            try
            {
                if (File.Exists(imagePath))
                {
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad; // 立即解码并释放文件句柄
                    bi.DecodePixelHeight = 110;                 // 缩略图按需解码,大图不占内存(行高上限 52@2x)
                    bi.UriSource = new Uri(imagePath);
                    bi.EndInit();
                    bi.Freeze();
                    Thumb = bi;
                }
            }
            catch { /* 文件损坏时仅不显示缩略图 */ }
        }
    }
}

/// <summary>截图展示项:小尺寸解码的缩略图 + 全路径(点击打开原图)。</summary>
public sealed class ScreenshotVm
{
    public string Id { get; }
    public string FullPath { get; }
    public ImageSource? Thumb { get; }
    public string Tip { get; }

    public ScreenshotVm(Screenshot s, string fullPath)
    {
        Id = s.Id;
        FullPath = fullPath;
        Tip = $"截图 · {s.CreatedTime:MM-dd HH:mm} · 点击查看";
        try
        {
            if (File.Exists(fullPath))
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad; // 立即解码并释放文件句柄
                bi.DecodePixelWidth = 160;                  // 缩略图按需解码,大图不占内存
                bi.UriSource = new Uri(fullPath);
                bi.EndInit();
                bi.Freeze();
                Thumb = bi;
            }
        }
        catch { /* 文件损坏时仅不显示缩略图 */ }
    }
}
