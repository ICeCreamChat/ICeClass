using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using static ICeClass.Receiver.BanbanClassroomStyle;

namespace ICeClass.Receiver;

internal sealed record CardQuizCardMark(int Number, string State);
internal sealed record CardQuizCardPanel(bool Overview, bool Radial, bool Grouped, bool PendingOnly, int Page, int Pages, CardQuizCardMark[] Cards, bool ReadOnly, int? Located);

/// <summary>Printed numbers stay clockwise. Only the detail face can exempt a card.</summary>
internal sealed class BanbanCardOverview : Canvas
{
    private const int GroupsPerPage = 6;
    private readonly Canvas _ring = new() { Width = BanbanClassroomWheel.Diameter, Height = BanbanClassroomWheel.Diameter };
    private readonly Button _back = MakeButton("返回");
    private readonly Button _scope = MakeButton("查看全班卡号");
    private readonly TextBlock _scopeLabel = Text("", 13, true);
    private readonly Border _scopeIcon = new();
    private readonly BanbanToolSector _previous, _next;
    private readonly TextBlock _title = Text("", 14, true), _count = Text("", 23, true), _total = Text("", 13);
    private readonly TextBlock _pageLabel = Text("", 12, muted: true);
    private readonly StackPanel _key = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 4 };
    private readonly List<BanbanToolSector> _cardPool = [];
    private readonly List<(int Number, int FirstCard, BanbanToolSector Button)> _cards = [];
    private CardQuizCardPanel? _panel;
    private CardQuizLesson? _lesson;
    private int _groupPage;
    private int[] _visibleNumbers = [];
    internal event Action<string,int?>? ActionRequested;

    internal BanbanCardOverview()
    {
        Width = Height = BanbanClassroomWheel.Diameter;
        IsVisible = false;
        const double buttonSize = 46;
        RoundButton(_back, buttonSize);
        _title.LineHeight = 16;
        _title.MaxWidth = 84;
        _title.TextWrapping = TextWrapping.NoWrap;
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        _count.LineHeight = 23;
        _total.FontSize = 13;
        _total.LineHeight = 16;
        _count.Foreground = ActionBlue;
        _total.VerticalAlignment = VerticalAlignment.Bottom; _total.Margin = new Thickness(0, 0, 0, 2);
        var tally = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center,
            Children = { _count, _total, _pageLabel } };
        _pageLabel.FontSize = 12;
        _pageLabel.LineHeight = 16;
        _pageLabel.VerticalAlignment = VerticalAlignment.Bottom;
        _pageLabel.Margin = new Thickness(3, 0, 0, 2);
        var backLabel = Text("返回", 13, true);
        backLabel.FontSize = 13;
        backLabel.LineHeight = 16;
        backLabel.FontWeight = FontWeight.SemiBold;
        _back.Content = new StackPanel { Spacing = 1, Children = { Glyph("arrow-left", 15, ActionBlue), backLabel } };
        _title.TextAlignment = TextAlignment.Center;
        var summary = new StackPanel { Width = 96, IsHitTestVisible = false, Children = { _title, tally } };
        SetLeft(summary, 72); SetTop(summary, 73);
        var legend = new Grid { Width = 80, IsHitTestVisible = false, Children = { _key } };
        SetLeft(legend, 80); SetTop(legend, 155);
        SetLeft(_back, (Width - buttonSize) / 2); SetTop(_back, 111);
        _back.Click += (_, _) => ActionRequested?.Invoke("back", null);
        // Both buttons stay inside the hub and have a gap between their hit targets.
        RoundButton(_scope, buttonSize);
        _scope.IsVisible = false;
        _scopeLabel.FontSize = 13;
        _scopeLabel.LineHeight = 16;
        _scopeLabel.FontWeight = FontWeight.SemiBold;
        _scopeLabel.Foreground = ActionBlue;
        _scopeLabel.TextAlignment = TextAlignment.Center;
        _scope.Content = new StackPanel { Spacing = 1, Children = { _scopeIcon, _scopeLabel } };
        SetLeft(_scope, 124); SetTop(_scope, 111);
        _scope.Click += (_, _) => {
            if (_scope.IsEffectivelyVisible && _scope.IsEnabled) ActionRequested?.Invoke("card-scope", null);
        };
        BanbanToolSector Page(string action, string label, string icon) {
            var button = new BanbanToolSector(action, BanbanToolSector.Band.Setup);
            button.SetFace(label + "卡号", action == "card-prev" ? "上页" : "下页", icon);
            button.Click += (_, _) => TurnPage(action == "card-prev" ? -1 : 1);
            return button;
        }
        _previous = Page("card-prev", "上一页", "arrow-left");
        _next = Page("card-next", "下一页", "arrow-right");
        Children.Add(_ring); Children.Add(_previous); Children.Add(_next);
        Children.Add(summary); Children.Add(legend); Children.Add(_back); Children.Add(_scope);
        AutomationProperties.SetLiveSetting(tally, AutomationLiveSetting.Polite);
        KeyDown += (_, e) => {
            if (e.Handled) return;
            if (e.Key is Key.PageDown or Key.PageUp)
            {
                TurnPage(e.Key == Key.PageDown ? 1 : -1);
                e.Handled = true;
                return;
            }
            if (e.Key is not (Key.Home or Key.End or Key.Left or Key.Right or Key.Up or Key.Down)) return;
            var buttons = _cards.Select(entry => (Button)entry.Button).Append(_next).Append(_previous).Append(_scope).Append(_back);
            StepFocus(buttons, buttons.FirstOrDefault(b => b.IsKeyboardFocusWithin), e.Key);
            e.Handled = true;
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && !IsVisible)
        {
            _panel = null;
            _lesson = null;
            _groupPage = 0;
        }
    }

    private void TurnPage(int delta)
    {
        if (_panel is null || _lesson is null || !(delta > 0 ? _next : _previous).IsVisible) return;
        if (_panel.Overview) ShowPage(_panel, _lesson, delta);
        else ActionRequested?.Invoke(delta > 0 ? "card-next" : "card-prev", null);
    }

    internal void Update(CardQuizCardPanel panel, CardQuizLesson lesson) => ShowPage(panel, lesson, 0);

    private void ShowPage(CardQuizCardPanel panel, CardQuizLesson lesson, int delta)
    {
        static int Start(int n) => (n - 1) / 10 * 10 + 1;
        var entered = !IsVisible || _panel?.Overview != panel.Overview;
        var actionChanged = CardAction(_panel, _lesson) != CardAction(panel, lesson);
        var detailDelta = !entered && !panel.Overview ? panel.Page - _panel!.Page : 0;
        var focused = _cards.FirstOrDefault(entry => entry.Button.IsFocused).Number;
        var hadCardFocus = focused > 0;
        if (_panel?.Grouped == true && !panel.Grouped && focused > 0)
        {
            // A pending-only map can shrink from decades to individual cards mid-scan.
            var remaining = panel.Cards.Where(mark => Start(mark.Number) == focused);
            focused = (remaining.FirstOrDefault(mark => mark.Number == panel.Located) ?? remaining.FirstOrDefault())?.Number ?? 0;
        }
        var wasNext = _next.IsFocused;
        var wasPrevious = _previous.IsFocused;
        var wasScope = _scope.IsFocused;
        // The bridge sends all overview marks, already sorted by the printed number.
        // Skip empty decades. Missing cards within an occupied decade keep their dot slots.
        var groups = panel.Grouped ? panel.Cards.GroupBy(mark => Start(mark.Number)).Select(g => g.ToArray()).ToArray() : [];
        var pages = panel.Overview ? 1 : Math.Max(1, panel.Pages);
        var page = panel.Overview ? 0 : panel.Page;
        if (groups.Length > 8)
        {
            pages = (groups.Length + GroupsPerPage - 1) / GroupsPerPage;
            var anchor = entered ? panel.Located : delta == 0 && focused > 0 ? focused : (int?)null;
            var index = anchor is int number ? Array.FindIndex(groups, g => Start(g[0].Number) == Start(number)) : -1;
            page = Math.Clamp(index >= 0 ? index / GroupsPerPage : entered ? 0 : _groupPage + delta, 0, pages - 1);
            groups = groups.Skip(page * GroupsPerPage).Take(GroupsPerPage).ToArray();
        }
        if (panel.Overview) _groupPage = page;
        var visibleNumbers = panel.Grouped ? groups.SelectMany(g => g).Select(m => m.Number).ToArray() :
            panel.Cards.Select(m => m.Number).ToArray();
        bool rebuild = entered || _panel?.Grouped != panel.Grouped || !_visibleNumbers.SequenceEqual(visibleNumbers);
        _visibleNumbers = visibleNumbers;
        _panel = panel;
        _lesson = lesson;
        if (rebuild)
        {
            _cards.Clear();
            var numbers = panel.Grouped ? groups.Select(g => Start(g[0].Number)).ToArray() : visibleNumbers;
            while (_ring.Children.Count > numbers.Length)
                _ring.Children.RemoveAt(_ring.Children.Count - 1);
            for (var i = 0; i < numbers.Length; i++)
            {
                if (i == _cardPool.Count) _cardPool.Add(CreateCardSector(i));
                var sector = _cardPool[i];
                var firstCard = panel.Grouped ? groups[i][0].Number : numbers[i];
                _cards.Add((numbers[i], firstCard, sector));
                if (i == _ring.Children.Count) _ring.Children.Add(sector);
            }
        }
        _previous.IsEnabled = _previous.IsVisible = page > 0;
        _next.IsEnabled = _next.IsVisible = page + 1 < pages;
        var slots = _cards.Count + (_previous.IsVisible ? 1 : 0) + (_next.IsVisible ? 1 : 0);
        for (var i = 0; i < _cards.Count; i++)
        {
            var (number, _, sector) = _cards[i];
            sector.Place(i, slots);
            sector.TabIndex = i;
            if (actionChanged) sector.InvalidateCardBinding();
            if (panel.Grouped) sector.SetCardGroup(number, groups[i]);
            else sector.SetCard(number, panel.Cards[i].State);
            AutomationProperties.SetHelpText(sector, panel.Overview ? "查看卡号" : panel.ReadOnly ? "只读" : lesson.Busy ? "正在处理" : "切换本轮免答");
        }
        if (_next.IsVisible) _next.Place(_cards.Count, slots);
        if (_previous.IsVisible) _previous.Place(slots - 1, slots);
        _next.TabIndex = _cards.Count;
        _previous.TabIndex = _cards.Count + 1;
        _scope.TabIndex = _cards.Count + 2;
        _back.TabIndex = _cards.Count + 3;
        UpdateHub(panel, lesson, page, pages);
        if (!IsEffectivelyVisible) return;
        if (entered) FocusCard(panel.Located);
        else if (wasScope && (!_scope.IsVisible || !_scope.IsEnabled)) _back.Focus();
        else if (wasNext && !_next.IsVisible) FocusCard(_cards.FirstOrDefault().Number);
        else if (wasPrevious && !_previous.IsVisible) FocusCard(_cards.LastOrDefault().Number);
        else if (!wasNext && !wasPrevious && (delta != 0 || detailDelta != 0))
            FocusCard(delta > 0 || detailDelta > 0 ? _cards.FirstOrDefault().Number : _cards.LastOrDefault().Number);
        else if (rebuild && hadCardFocus) FocusCard(focused);
    }

    private BanbanToolSector CreateCardSector(int index)
    {
        var sector = new BanbanToolSector("card", BanbanToolSector.Band.Setup) { IsVisible = true };
        sector.Click += (_, _) =>
        {
            if (!IsEffectivelyVisible || sector.Parent != _ring || index >= _cards.Count) return;
            var number = sector.ClickedCard ?? _cards[index].FirstCard;
            if (number != 0 && CardAction(_panel, _lesson) is { } action) ActionRequested?.Invoke(action, number);
        };
        return sector;
    }

    private static string? CardAction(CardQuizCardPanel? panel, CardQuizLesson? lesson) => panel switch
    {
        { Overview: true } => "card-locate",
        { Overview: false, PendingOnly: false, ReadOnly: false }
            when lesson is { Busy: false, Phase: "collect" or "paused" } => "card-toggle",
        _ => null
    };

    private void UpdateHub(CardQuizCardPanel panel, CardQuizLesson lesson, int page, int pages)
    {
        var showScope = panel.Overview && lesson.Phase is ("collect" or "paused");
        if (_scope.IsVisible != showScope)
        {
            _scope.IsVisible = showScope;
            SetLeft(_back, showScope ? 70 : (Width - _back.Width) / 2);
        }
        _scope.IsEnabled = showScope && !lesson.Busy;
        if (showScope)
        {
            var label = panel.PendingOnly ? "全班" : "待收";
            if (_scopeLabel.Text != label)
            {
                _scopeLabel.Text = label;
                _scopeIcon.Child = Glyph(panel.PendingOnly ? "layout-grid" : "list-checks", 15, ActionBlue);
                var name = panel.PendingOnly ? "查看全班卡号" : "只看待收卡号";
                AutomationProperties.SetName(_scope, name);
                ToolTip.SetTip(_scope, name);
            }
        }
        var status = panel.PendingOnly ? "待收" : lesson.Phase == "result" ? "已答" : "已收";
        var option = lesson.Kind == "multiple" && lesson.Phase != "result" ? lesson.Option + " 项" : "";
        _title.Text = panel.Overview ? option + (lesson.ParticipantCount == 0 ? (lesson.Phase == "result" ? "本轮未收到卡" : "等待举卡") : lesson.Expected == 0 ? "全员免答" :
            panel.PendingOnly && lesson.Missing.Length == 0 ? (lesson.ParticipantCount.HasValue ? "暂无待收" : "已收齐") : status) :
            option + (lesson.Phase == "result" ? "已封存" : panel.ReadOnly ? "只读" : "点卡免答");
        _title.FontSize = _title.Text.Length >= 7 ? 13 : 14;
        var count = panel.PendingOnly ? lesson.Missing.Length : lesson.Received;
        _count.Text = panel.Overview ? count.ToString() : pages > 1 ? (page + 1).ToString() : "卡号";
        _total.Text = panel.Overview ? (lesson.ParticipantCount.HasValue ? "人" : "/ " + lesson.Expected) : pages > 1 ? "/ " + pages + " 页" : "";
        _total.IsVisible = _total.Text.Length > 0 && (!panel.Overview || lesson.Expected > 0);
        _pageLabel.IsVisible = panel.Overview && pages > 1;
        _pageLabel.Text = _pageLabel.IsVisible ? $"{page + 1}/{pages}" : "";
        // Common states already read from the tally. Explain the exceptional symbols once, at the hub.
        var partial = panel.Cards.Any(mark => mark.State == "partial");
        var abstained = panel.Cards.Any(mark => mark.State == "abstained");
        var exempt = panel.Cards.Any(mark => mark.State == "exempt");
        if (!Equals(_key.Tag,(partial,abstained,exempt)))
        {
            _key.Tag = (partial,abstained,exempt); _key.Children.Clear();
            void Legend(string state, string label)
            {
                var text = Text(label, 11);
                text.FontSize = 11;
                text.LineHeight = 14;
                _key.Children.Add(BanbanToolSector.CardMark(state, 7, ActionBlue));
                _key.Children.Add(text);
            }
            if (partial) Legend("partial","未完");
            if (abstained) Legend("abstained","弃权");
            if (exempt) Legend("exempt","免答");
            _key.IsVisible = partial || abstained || exempt;
        }
        AutomationProperties.SetName(_back, "返回");
        var pageHint = $"第 {page + 1} 页，共 {pages} 页";
        var population = lesson.ParticipantCount is int members ? $"截至本轮已参与 {members} 人" : $"应答 {lesson.Expected} 人";
        AutomationProperties.SetHelpText(_back, panel.Overview ? $"{_title.Text} {count}，{population}，{pageHint}" : $"{pageHint}，{_title.Text}");
    }

    internal void FocusCard(int? number)
    {
        var target = _cards.FirstOrDefault(entry => entry.Number == number ||
            _panel?.Grouped == true && number >= entry.Number && number < entry.Number + 10).Button;
        ((Button?)target ?? _back).Focus();
    }
}
