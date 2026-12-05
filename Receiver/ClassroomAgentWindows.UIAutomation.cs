using System.Runtime.InteropServices;

namespace ICeClass.Receiver;

internal sealed class WindowsUiAutomation
{
    private const int ElementNotAvailable = unchecked((int)0x80040201);
    private const int NotSupported = unchecked((int)0x80040204);
    private const int TreeScopeSubtree = 0x7;

    // Keep the client and elements local to the windowless MTA operation.
    private readonly IUIAutomation _client = (IUIAutomation)new CUIAutomation();

    internal IUIAutomationElement FromHandle(nint handle) => _client.ElementFromHandle(handle)
        ?? throw new InvalidOperationException("无法读取所选窗口的控件，请重新查看。");

    internal IUIAutomationElement? FromPoint(int x, int y) => _client.ElementFromPoint(new(x, y));

    internal IUIAutomationElement? FocusedElement => _client.GetFocusedElement();

    internal IUIAutomationTreeWalker ControlViewWalker => _client.GetControlViewWalker();

    internal IUIAutomationElement? FindByRuntimeId(IUIAutomationElement root, int[] runtimeId) =>
        root.FindFirst(TreeScopeSubtree, _client.CreatePropertyCondition(PropertyId.RuntimeId, runtimeId));

    internal static bool IsElementNotAvailable(COMException error) => error.ErrorCode == ElementNotAvailable;

    internal static bool? ReadIsPassword(IUIAutomationElement element)
    {
        // Ignore the UIA default so an unsupported property cannot look like an explicit false.
        try { return element.GetCurrentPropertyValueEx(PropertyId.IsPassword, ignoreDefaultValue: true) as bool?; }
        catch (COMException error) when (error.ErrorCode == NotSupported) { return null; }
    }

    internal static T? GetPattern<T>(IUIAutomationElement element, PatternId patternId) where T : class
    {
        try { return element.GetCurrentPattern(patternId) as T; }
        catch (COMException error) when (error.ErrorCode == NotSupported) { return null; }
    }

    // Windows SDK UIAutomationClient.h and UIAutomationCore.h. Each vtable gap
    // reserves the SDK slots between the declared methods on that interface.
    internal enum PropertyId
    {
        RuntimeId = 30000,
        ControlType = 30003,
        Name = 30005,
        HasKeyboardFocus = 30008,
        IsKeyboardFocusable = 30009,
        IsEnabled = 30010,
        AutomationId = 30011,
        LabeledBy = 30018,
        IsPassword = 30019,
        IsOffscreen = 30022
    }

    internal enum PatternId
    {
        Invoke = 10000,
        Value = 10002,
        RangeValue = 10003,
        Scroll = 10004,
        ExpandCollapse = 10005,
        SelectionItem = 10010,
        Toggle = 10015
    }

    internal enum ControlType
    {
        Button = 50000,
        Calendar = 50001,
        CheckBox = 50002,
        ComboBox = 50003,
        Edit = 50004,
        Hyperlink = 50005,
        Image = 50006,
        ListItem = 50007,
        List = 50008,
        Menu = 50009,
        MenuBar = 50010,
        MenuItem = 50011,
        ProgressBar = 50012,
        RadioButton = 50013,
        ScrollBar = 50014,
        Slider = 50015,
        Spinner = 50016,
        StatusBar = 50017,
        Tab = 50018,
        TabItem = 50019,
        Text = 50020,
        ToolBar = 50021,
        ToolTip = 50022,
        Tree = 50023,
        TreeItem = 50024,
        Custom = 50025,
        Group = 50026,
        Thumb = 50027,
        DataGrid = 50028,
        DataItem = 50029,
        Document = 50030,
        SplitButton = 50031,
        Window = 50032,
        Pane = 50033,
        Header = 50034,
        HeaderItem = 50035,
        Table = 50036,
        TitleBar = 50037,
        Separator = 50038,
        SemanticZoom = 50039,
        AppBar = 50040
    }

    internal enum ToggleState { Off, On, Indeterminate }
    internal enum ExpandCollapseState { Collapsed, Expanded, PartiallyExpanded, LeafNode }
    internal enum ScrollAmount { LargeDecrement, SmallDecrement, NoAmount, LargeIncrement, SmallIncrement }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct ScreenPoint(int x, int y)
    {
        private readonly int _x = x;
        private readonly int _y = y;
    }

    [ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e")]
    private class CUIAutomation { }

    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        void _VtblGap1_3(); // CompareElements, CompareRuntimeIds, GetRootElement.
        IUIAutomationElement? ElementFromHandle(nint hwnd);
        IUIAutomationElement? ElementFromPoint(ScreenPoint point);
        IUIAutomationElement? GetFocusedElement();
        void _VtblGap2_5(); // GetRootElementBuildCache through CreateTreeWalker.
        IUIAutomationTreeWalker GetControlViewWalker();
        void _VtblGap3_8(); // get_ContentViewWalker through CreateFalseCondition.
        IUIAutomationCondition CreatePropertyCondition(PropertyId propertyId, [MarshalAs(UnmanagedType.Struct)] object value);
    }

    [ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationCondition { }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationElement
    {
        void SetFocus();
        [return: MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)]
        int[]? GetRuntimeId();
        IUIAutomationElement? FindFirst(int scope, IUIAutomationCondition condition);
        void _VtblGap1_4(); // FindAll through BuildUpdatedCache.
        [return: MarshalAs(UnmanagedType.Struct)]
        object? GetCurrentPropertyValue(PropertyId propertyId);
        [return: MarshalAs(UnmanagedType.Struct)]
        object? GetCurrentPropertyValueEx(PropertyId propertyId, [MarshalAs(UnmanagedType.Bool)] bool ignoreDefaultValue);
        void _VtblGap2_4(); // GetCachedPropertyValue through GetCachedPatternAs.
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object? GetCurrentPattern(PatternId patternId);
    }

    [ComImport, Guid("4042c624-389c-4afc-a630-9df854a541fc"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationTreeWalker
    {
        void _VtblGap1_1(); // GetParentElement.
        IUIAutomationElement? GetFirstChildElement(IUIAutomationElement element);
        void _VtblGap2_1(); // GetLastChildElement.
        IUIAutomationElement? GetNextSiblingElement(IUIAutomationElement element);
    }

    [ComImport, Guid("fb377fbe-8ea6-46d5-9c73-6499642d3059"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationInvokePattern
    {
        void Invoke();
    }

    [ComImport, Guid("a94cd8b1-0844-4cd6-9d2d-640537ab39e9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationValuePattern
    {
        void SetValue([MarshalAs(UnmanagedType.BStr)] string value);
        string? CurrentValue { [return: MarshalAs(UnmanagedType.BStr)] get; }
        bool CurrentIsReadOnly { [return: MarshalAs(UnmanagedType.Bool)] get; }
    }

    [ComImport, Guid("94cf8058-9b8d-4ab9-8bfd-4cd0a33c8c70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationTogglePattern
    {
        void Toggle();
        ToggleState CurrentToggleState { get; }
    }

    [ComImport, Guid("a8efa66a-0fda-421a-9194-38021f3578ea"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationSelectionItemPattern
    {
        void Select();
        void _VtblGap1_2(); // AddToSelection, RemoveFromSelection.
        bool CurrentIsSelected { [return: MarshalAs(UnmanagedType.Bool)] get; }
    }

    [ComImport, Guid("619be086-1f4e-4ee4-bafa-210128738730"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationExpandCollapsePattern
    {
        void Expand();
        void Collapse();
        ExpandCollapseState CurrentExpandCollapseState { get; }
    }

    [ComImport, Guid("88f4d42a-e881-459d-a77c-73bbbb7e02dc"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationScrollPattern
    {
        void Scroll(ScrollAmount horizontalAmount, ScrollAmount verticalAmount);
        void _VtblGap1_1(); // SetScrollPercent.
        double CurrentHorizontalScrollPercent { get; }
        double CurrentVerticalScrollPercent { get; }
        void _VtblGap2_2(); // get_CurrentHorizontalViewSize, get_CurrentVerticalViewSize.
        bool CurrentHorizontallyScrollable { [return: MarshalAs(UnmanagedType.Bool)] get; }
        bool CurrentVerticallyScrollable { [return: MarshalAs(UnmanagedType.Bool)] get; }
    }

    [ComImport, Guid("59213f4f-7346-49e5-b120-80555987a148"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationRangeValuePattern
    {
        void SetValue(double value);
        double CurrentValue { get; }
        bool CurrentIsReadOnly { [return: MarshalAs(UnmanagedType.Bool)] get; }
        double CurrentMaximum { get; }
        double CurrentMinimum { get; }
    }
}
