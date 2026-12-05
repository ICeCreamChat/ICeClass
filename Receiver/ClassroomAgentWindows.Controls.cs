using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using static ICeClass.Receiver.WindowsUiAutomation;

namespace ICeClass.Receiver;

internal sealed partial class ClassroomAgentWindows
{
    private static readonly HashSet<string> ControlActions = new(StringComparer.Ordinal)
    {
        "invoke_control", "set_control_value", "type_text", "select_control", "set_control_toggle",
        "expand_control", "collapse_control", "scroll_control", "set_control_range", "focus_control", "press_control_key"
    };

    private static readonly string[] PasswordWords = ["密码", "口令", "password", "passcode", "passphrase"];
    private const int MaximumControlScan = 800;
    private readonly record struct ControlIdentity(string Name, ControlType Type, string AutomationId, bool CanReadValue);

    private JsonObject InspectControls(WindowsUiAutomation automation, string windowId, Target target, CancellationToken token, JsonElement args = default)
    {
        var query = args.ValueKind == JsonValueKind.Object ? ClassroomAgentService.Text(args, "query", 100, false) : "";
        var scope = args.ValueKind == JsonValueKind.Object ? ClassroomAgentService.Text(args, "controlId", 100, false) : "";
        var root = scope.Length > 0 ? ResolveControl(automation, windowId, target, scope, token, false) : automation.FromHandle(target.Handle);
        var walker = automation.ControlViewWalker;
        var queue = new Queue<(IUIAutomationElement Element, int Depth, string? Parent)>();
        queue.Enqueue((root, 0, null));
        var controls = new JsonArray();
        var published = new Dictionary<string, ControlTarget>();
        if (scope.Length > 0)
        {
            lock (_gate) if (_controls.TryGetValue(scope, out var saved)) published[scope] = saved;
        }
        var scanned = 0;
        var characters = 0;
        while (queue.Count > 0 && controls.Count < 60 && scanned++ < MaximumControlScan && characters < 4000)
        {
            token.ThrowIfCancellationRequested();
            var (element, depth, parent) = queue.Dequeue();
            try
            {
                // Do not traverse password subtrees, including text providers.
                if (ReadPublicControlIdentity(element) is not { } identity || element.GetCurrentPropertyValue(PropertyId.IsOffscreen) is true) continue;
                var item = DescribeControl(element, identity, query);
                var name = item["name"]!.GetValue<string>();
                var value = item["value"]?.GetValue<string>() ?? "";
                if ((name.Length > 0 || item["actions"]!.AsArray().Count > 0) &&
                    (query.Length == 0 || name.Contains(query, StringComparison.OrdinalIgnoreCase) || value.Contains(query, StringComparison.OrdinalIgnoreCase)) &&
                    element.GetRuntimeId() is { Length: > 0 } runtime)
                {
                    var id = ClassroomAgentPolicy.Identity(windowId + ":" + string.Join('.', runtime));
                    item["id"] = id;
                    item["parentId"] = parent;
                    item["depth"] = depth;
                    published[id] = new(windowId, runtime, identity.Name, (int)identity.Type, identity.AutomationId, DateTime.UtcNow);
                    controls.Add(item);
                    characters += name.Length + value.Length;
                    parent = id;
                }
                if (depth >= 14) continue;
                var child = walker.GetFirstChildElement(element);
                while (child is not null && queue.Count < MaximumControlScan)
                {
                    queue.Enqueue((child, depth + 1, parent));
                    child = walker.GetNextSiblingElement(child);
                }
            }
            catch (COMException error) when (IsElementNotAvailable(error)) { }
        }
        lock (_gate)
        {
            // Only the current observation authorizes subsequent input. A page
            // change must not leave actionable fields from its previous page.
            foreach (var id in _controls.Where(p => p.Value.WindowId == windowId).Select(p => p.Key).ToArray()) _controls.Remove(id);
            foreach (var (id, saved) in published) _controls[id] = saved;
        }
        return new() { ["controls"] = controls, ["targetId"] = windowId, ["verified"] = true,
            ["truncated"] = queue.Count > 0, ["query"] = query,
            ["detail"] = "已读取当前界面的文字、控件和状态。" };
    }

    private static ControlIdentity? ReadPublicControlIdentity(IUIAutomationElement element)
    {
        var isPassword = ReadIsPassword(element);
        if (isPassword is true || element.GetCurrentPropertyValue(PropertyId.ControlType) is not int id) return null;
        var type = (ControlType)id;
        // Some providers omit IsPassword for the whole tree. Keep structural and
        // non-text controls discoverable, but require an explicit false for text input.
        if (isPassword is null && (type is ControlType.Edit or ControlType.Document ||
            type == ControlType.Custom && element.GetCurrentPropertyValue(PropertyId.IsKeyboardFocusable) is true)) return null;
        var name = element.GetCurrentPropertyValue(PropertyId.Name) as string ?? "";
        var automationId = element.GetCurrentPropertyValue(PropertyId.AutomationId) as string ?? "";
        if (LooksLikePasswordField(type == ControlType.Edit, name, automationId)) return null;
        return new(name, type, automationId, isPassword is false);
    }

    private static bool LooksLikePasswordField(bool isEdit, string name, string automationId) =>
        isEdit && PasswordWords.Any(word =>
            name.Contains(word, StringComparison.OrdinalIgnoreCase) || automationId.Contains(word, StringComparison.OrdinalIgnoreCase));

    private static string ControlExcerpt(string text, int length, string query)
    {
        if (text.Length <= length) return text;
        var match = query.Length > 0 ? text.IndexOf(query, StringComparison.OrdinalIgnoreCase) : -1;
        var start = match < 0 ? 0 : Math.Clamp(match - (length - query.Length) / 2, 0, text.Length - length);
        return text.Substring(start, length);
    }

    private static JsonObject DescribeControl(IUIAutomationElement element, ControlIdentity identity, string query)
    {
        var name = identity.Name;
        if (name.Length == 0 && element.GetCurrentPropertyValue(PropertyId.LabeledBy) is IUIAutomationElement label &&
            ReadPublicControlIdentity(label) is { } publicLabel) name = publicLabel.Name;
        var actions = new JsonArray();
        var item = new JsonObject { ["name"] = ControlExcerpt(name, 120, query),
            ["type"] = (Enum.IsDefined(identity.Type) ? identity.Type : ControlType.Custom).ToString(),
            ["enabled"] = element.GetCurrentPropertyValue(PropertyId.IsEnabled) is true,
            ["focused"] = element.GetCurrentPropertyValue(PropertyId.HasKeyboardFocus) is true, ["actions"] = actions };
        if (element.GetCurrentPropertyValue(PropertyId.IsKeyboardFocusable) is true) { actions.Add("focus_control"); actions.Add("press_control_key"); }
        if (identity.CanReadValue && GetPattern<IUIAutomationValuePattern>(element, PatternId.Value) is { } value)
        {
            var isReadOnly = value.CurrentIsReadOnly;
            item["value"] = ControlExcerpt(value.CurrentValue ?? "", 600, query);
            item["editable"] = !isReadOnly;
            if (!isReadOnly) actions.Add("set_control_value");
        }
        if (GetPattern<IUIAutomationInvokePattern>(element, PatternId.Invoke) is not null) actions.Add("invoke_control");
        if (GetPattern<IUIAutomationTogglePattern>(element, PatternId.Toggle) is { } toggle)
        {
            item["toggleState"] = toggle.CurrentToggleState.ToString();
            actions.Add("set_control_toggle"); actions.Add("invoke_control");
        }
        if (GetPattern<IUIAutomationSelectionItemPattern>(element, PatternId.SelectionItem) is { } select)
        {
            item["selected"] = select.CurrentIsSelected;
            actions.Add("select_control");
        }
        if (GetPattern<IUIAutomationExpandCollapsePattern>(element, PatternId.ExpandCollapse) is { } expand)
        {
            var expansion = expand.CurrentExpandCollapseState;
            item["expandState"] = expansion.ToString();
            if (expansion != ExpandCollapseState.LeafNode) { actions.Add("expand_control"); actions.Add("collapse_control"); }
        }
        if (GetPattern<IUIAutomationScrollPattern>(element, PatternId.Scroll) is { } scroll)
        {
            item["verticalScroll"] = scroll.CurrentVerticalScrollPercent;
            item["horizontalScroll"] = scroll.CurrentHorizontalScrollPercent;
            if (scroll.CurrentVerticallyScrollable || scroll.CurrentHorizontallyScrollable) actions.Add("scroll_control");
        }
        if (GetPattern<IUIAutomationRangeValuePattern>(element, PatternId.RangeValue) is { } range)
        {
            item["rangeValue"] = range.CurrentValue; item["minimum"] = range.CurrentMinimum; item["maximum"] = range.CurrentMaximum;
            if (!range.CurrentIsReadOnly) actions.Add("set_control_range");
        }
        return item;
    }

    private static IUIAutomationElement? FindObservedControl(WindowsUiAutomation automation, IUIAutomationElement root,
        int[] runtimeId, CancellationToken token)
    {
        var found = automation.FindByRuntimeId(root, runtimeId);
        if (found is not null) return found;

        // Some embedded providers are visible to the control-view walker but
        // FindFirst does not match their RuntimeId property condition.
        var walker = automation.ControlViewWalker;
        var pending = new Queue<(IUIAutomationElement Element, int Depth)>();
        pending.Enqueue((root, 0));
        var scanned = 0;
        while (pending.Count > 0 && scanned++ < MaximumControlScan)
        {
            token.ThrowIfCancellationRequested();
            var (element, depth) = pending.Dequeue();
            try
            {
                if (ReadPublicControlIdentity(element) is null || element.GetCurrentPropertyValue(PropertyId.IsOffscreen) is true) continue;
                if (element.GetRuntimeId() is { } candidate && candidate.AsSpan().SequenceEqual(runtimeId)) return element;
                if (depth >= 14) continue;
                var child = walker.GetFirstChildElement(element);
                while (child is not null && pending.Count + scanned < MaximumControlScan)
                {
                    pending.Enqueue((child, depth + 1));
                    child = walker.GetNextSiblingElement(child);
                }
            }
            catch (COMException error) when (IsElementNotAvailable(error)) { }
        }
        return null;
    }

    private IUIAutomationElement ResolveControl(WindowsUiAutomation automation, string windowId, Target target, string controlId,
        CancellationToken token, bool requireEnabled = true)
    {
        ControlTarget? saved;
        lock (_gate) _controls.TryGetValue(controlId, out saved);
        if (saved is null || saved.WindowId != windowId || (DateTime.UtcNow - saved.Seen).TotalMinutes > 2)
            throw new InvalidOperationException("控件信息已过期，请重新查看当前界面。");
        var root = automation.FromHandle(target.Handle);
        var element = FindObservedControl(automation, root, saved.RuntimeId, token);
        if (element is null) throw new InvalidOperationException("目标控件已离开当前界面，请重新查看。");
        if (ReadPublicControlIdentity(element) is not { } identity || element.GetCurrentPropertyValue(PropertyId.IsOffscreen) is true ||
            requireEnabled && element.GetCurrentPropertyValue(PropertyId.IsEnabled) is not true || identity.Name != saved.Name ||
            (int)identity.Type != saved.Type || identity.AutomationId != saved.AutomationId)
            throw new InvalidOperationException("控件已变化、不可见或不可操作，请重新查看。");
        return element;
    }

    private JsonObject WaitForControl(WindowsUiAutomation automation, string windowId, Target target, JsonElement args, CancellationToken token)
    {
        var query = ClassroomAgentService.Text(args, "query", 100);
        var clock = Stopwatch.StartNew();
        JsonObject result;
        do
        {
            result = InspectControls(automation, windowId, target, token, args);
            if (result["controls"]!.AsArray().Count > 0)
            { result["detail"] = "已在当前界面核对到：" + query; return result; }
            if (token.WaitHandle.WaitOne(120)) token.ThrowIfCancellationRequested();
        } while (clock.Elapsed < TimeSpan.FromSeconds(3));
        result["verified"] = false;
        result["detail"] = "当前界面暂未出现：" + query;
        return result;
    }

    private JsonObject Control(WindowsUiAutomation automation, string action, string windowId, Target target, JsonElement args,
        IReadOnlyList<AgentApplication> apps, CancellationToken token)
    {
        var element = ResolveControl(automation, windowId, target, ClassroomAgentService.Text(args, "controlId", 100), token);
        token.ThrowIfCancellationRequested();
        Focus(target);
        if (ReadPublicControlIdentity(element) is not { } identity) throw new InvalidOperationException("不会操作密码或其他私密输入框。");
        Func<bool>? verify = null;
        var detail = "已调用选定控件，请根据最新界面核对结果。";
        if (action == "invoke_control")
        {
            if (GetPattern<IUIAutomationInvokePattern>(element, PatternId.Invoke) is { } invoke) invoke.Invoke();
            else if (GetPattern<IUIAutomationTogglePattern>(element, PatternId.Toggle) is { } toggle) toggle.Toggle();
            else if (GetPattern<IUIAutomationSelectionItemPattern>(element, PatternId.SelectionItem) is { } selection) selection.Select();
            else throw new InvalidOperationException("控件不支持调用，请按当前控件报告的操作选择。");
            // A button invocation is dispatch, not proof of a successful save,
            // submission or navigation. Return its actual new UI for reasoning.
        }
        else if (action is "set_control_value" or "type_text")
        {
            var text = ClassroomAgentService.Text(args, "text", 2000, false);
            if (!identity.CanReadValue || GetPattern<IUIAutomationValuePattern>(element, PatternId.Value) is not { } value || value.CurrentIsReadOnly)
                throw new InvalidOperationException("所选控件不支持安全填写，不会向未知输入焦点打字。");
            value.SetValue(text);
            verify = () => ReadPublicControlIdentity(element) is { CanReadValue: true } && value.CurrentValue == text;
            detail = "已填写所选输入框并核对其值。";
        }
        else if (action == "set_control_toggle")
        {
            var expected = args.GetProperty("checked").GetBoolean() ? ToggleState.On : ToggleState.Off;
            var toggle = GetPattern<IUIAutomationTogglePattern>(element, PatternId.Toggle) ?? throw new InvalidOperationException("此控件不支持勾选。");
            for (var step = 0; step < 3 && toggle.CurrentToggleState != expected; step++)
            {
                token.ThrowIfCancellationRequested();
                var previous = toggle.CurrentToggleState;
                toggle.Toggle();
                if (!WaitFor(() => toggle.CurrentToggleState != previous, token)) break;
            }
            verify = () => toggle.CurrentToggleState == expected;
            detail = "已核对控件的勾选状态。";
        }
        else if (action == "select_control")
        {
            var selection = GetPattern<IUIAutomationSelectionItemPattern>(element, PatternId.SelectionItem) ?? throw new InvalidOperationException("此控件不支持选择。");
            if (!selection.CurrentIsSelected) selection.Select();
            verify = () => selection.CurrentIsSelected;
            detail = "已核对选中项。";
        }
        else if (action is "expand_control" or "collapse_control")
        {
            var expansion = GetPattern<IUIAutomationExpandCollapsePattern>(element, PatternId.ExpandCollapse) ?? throw new InvalidOperationException("此控件不支持展开或收起。");
            var expected = action == "expand_control" ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
            if (expansion.CurrentExpandCollapseState != expected)
            { if (action == "expand_control") expansion.Expand(); else expansion.Collapse(); }
            verify = () => expansion.CurrentExpandCollapseState == expected;
            detail = "已核对控件的展开状态。";
        }
        else if (action == "scroll_control")
        {
            var scroll = GetPattern<IUIAutomationScrollPattern>(element, PatternId.Scroll) ?? throw new InvalidOperationException("此区域不支持滚动。");
            var beforeVertical = scroll.CurrentVerticalScrollPercent;
            var beforeHorizontal = scroll.CurrentHorizontalScrollPercent;
            var direction = ClassroomAgentService.Text(args, "direction", 10);
            if (direction is not ("up" or "down" or "left" or "right")) throw new InvalidOperationException("滚动方向不正确。");
            var vertical = direction is "up" or "down";
            if (vertical ? !scroll.CurrentVerticallyScrollable : !scroll.CurrentHorizontallyScrollable) throw new InvalidOperationException("此区域在该方向没有可滚动的内容。");
            var amount = direction is "up" or "left" ? ScrollAmount.LargeDecrement : ScrollAmount.LargeIncrement;
            scroll.Scroll(vertical ? ScrollAmount.NoAmount : amount, vertical ? amount : ScrollAmount.NoAmount);
            verify = () => vertical ? scroll.CurrentVerticalScrollPercent != beforeVertical : scroll.CurrentHorizontalScrollPercent != beforeHorizontal;
            detail = "已核对所选区域的滚动位置。";
        }
        else if (action == "set_control_range")
        {
            var value = args.GetProperty("value").GetDouble();
            var range = GetPattern<IUIAutomationRangeValuePattern>(element, PatternId.RangeValue) ?? throw new InvalidOperationException("此控件不支持数值调整。");
            if (!double.IsFinite(value) || range.CurrentIsReadOnly || value < range.CurrentMinimum || value > range.CurrentMaximum)
                throw new InvalidOperationException("数值超出控件允许范围。");
            range.SetValue(value);
            verify = () => Math.Abs(range.CurrentValue - value) < 0.0001;
            detail = "已核对控件数值。";
        }
        else if (action == "focus_control")
        {
            element.SetFocus(); verify = () => element.GetCurrentPropertyValue(PropertyId.HasKeyboardFocus) is true;
            detail = "已切到所选控件。";
        }
        else if (action == "press_control_key")
        {
            ushort[] keys = ClassroomAgentService.Text(args, "key", 20) switch
            {
                "enter" => [0x0D], "escape" => [0x1B], "space" => [0x20], "tab" => [0x09], "shift_tab" => [0x10, 0x09],
                "up" => [0x26], "down" => [0x28], "left" => [0x25], "right" => [0x27], "home" => [0x24], "end" => [0x23],
                "page_up" => [0x21], "page_down" => [0x22], _ => throw new InvalidOperationException("仅支持所选控件的标准导航按键。")
            };
            element.SetFocus();
            if (!WaitFor(() => element.GetCurrentPropertyValue(PropertyId.HasKeyboardFocus) is true, token))
                throw new InvalidOperationException("目标控件未获得输入焦点，未发送按键。");
            if (ReadPublicControlIdentity(element) is null) throw new InvalidOperationException("不会操作密码或其他私密输入框。");
            Keys(target, keys, token);
            detail = "已向所选控件发送导航按键，请根据最新界面核对结果。";
        }
        bool Reached()
        {
            try { return verify?.Invoke() == true; }
            catch (COMException error) when (IsElementNotAvailable(error)) { return false; }
        }
        var verified = verify is not null && WaitFor(Reached, token);
        token.ThrowIfCancellationRequested();
        // UIA callbacks may update their peers asynchronously after Invoke.
        // This is an observation, never a replay of the original action.
        if (verify is null && token.WaitHandle.WaitOne(100)) token.ThrowIfCancellationRequested();
        var desktop = Inspect(apps, token);
        var stillVisible = IsWindow(target.Handle) && IsWindowVisible(target.Handle) && ReadTarget(target.Handle).Title == target.Title;
        var query = ClassroomAgentService.Text(args, "query", 100, false);
        if (action == "invoke_control" && stillVisible && query.Length > 0)
        {
            var observed = WaitForControl(automation, windowId, target, JsonSerializer.SerializeToElement(new { query }), token);
            verified = observed["verified"]?.GetValue<bool>() == true;
            detail = observed["detail"]!.GetValue<string>();
        }
        var result = stillVisible ? InspectControls(automation, windowId, target, token) : new JsonObject { ["targetId"] = windowId, ["controls"] = new JsonArray(), ["windowChanged"] = true };
        result["windows"] = desktop["windows"]?.DeepClone();
        result["performed"] = true; result["verified"] = verified;
        result["detail"] = !stillVisible ? "操作后窗口已关闭或切换，请根据当前窗口继续核对。"
            : verify is not null && !verified ? "操作已发出，控件状态尚未达到目标，请核对最新界面。" : detail;
        return result;
    }
}
