using System;
using System.Runtime.InteropServices;
using System.Text;

namespace RevitMCP.Cli.Dialogs
{
    internal static class Win32DialogNative
    {
        public const uint GW_OWNER = 4;
        public const int GWL_STYLE = -16;
        public const int GWL_EXSTYLE = -20;
        public const uint WS_POPUP = 0x80000000;
        public const uint WS_EX_TOOLWINDOW = 0x00000080;
        public const uint BM_CLICK = 0x00F5;
        public const uint WM_CLOSE = 0x0010;
        public const int UIA_ButtonControlTypeId = 50000;
        public const int UIA_TextControlTypeId = 50020;
        public const int UIA_InvokePatternId = 10000;

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowEnabled(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetLastActivePopup(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        public static extern int GetDlgCtrlID(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
        private static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);

        public static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
            IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : GetWindowLong32(hWnd, nIndex);

        [DllImport("user32.dll")]
        public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        // Minimal COM interop declarations for Windows UI Automation (UIAutomationCore.dll)
        public enum TreeScope
        {
            TreeScope_Element = 1,
            TreeScope_Children = 2,
            TreeScope_Descendants = 4,
            TreeScope_Subtree = 7
        }

        [ComImport]
        [Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E")]
        public class CUIAutomation
        {
        }

        [ComImport]
        [Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IUIAutomation
        {
            void CompareElements();
            void CompareRuntimeIds();
            void GetRootElement();
            IUIAutomationElement? ElementFromHandle(IntPtr hwnd);
            void ElementFromPoint();
            void GetFocusedElement();
            void GetRootElementBuildCache();
            void ElementFromHandleBuildCache();
            void ElementFromPointBuildCache();
            void GetFocusedElementBuildCache();
            void CreateTreeWalker();
            void get_ControlViewWalker();
            void get_ContentViewWalker();
            void get_RawViewWalker();
            void get_RawViewCondition();
            void get_ControlViewCondition();
            void get_ContentViewCondition();
            void CreateCacheRequest();
            IUIAutomationCondition CreateTrueCondition();
        }

        [ComImport]
        [Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IUIAutomationCondition
        {
        }

        [ComImport]
        [Guid("14314595-B4BC-4055-95F2-58F2E42C9855")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IUIAutomationElementArray
        {
            int Length { get; }
            IUIAutomationElement GetElement(int index);
        }

        [ComImport]
        [Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IUIAutomationElement
        {
            void SetFocus();
            void GetRuntimeId();
            void FindFirst();
            IUIAutomationElementArray? FindAll(TreeScope scope, IUIAutomationCondition condition);
            void FindFirstBuildCache();
            void FindAllBuildCache();
            void BuildUpdatedCache();
            void GetCurrentPropertyValue();
            void GetCurrentPropertyValueEx();
            void GetCachedPropertyValue();
            void GetCachedPropertyValueEx();
            [return: MarshalAs(UnmanagedType.IUnknown)]
            object? GetCurrentPatternAs();
            void GetCachedPatternAs();
            [return: MarshalAs(UnmanagedType.IUnknown)]
            object? GetCurrentPattern(int patternId);
            void GetCachedPattern();
            void GetCachedParent();
            void GetCachedChildren();
            int CurrentProcessId { get; }
            int CurrentControlType { get; }
            string? CurrentLocalizedControlType { [return: MarshalAs(UnmanagedType.BStr)] get; }
            string? CurrentName { [return: MarshalAs(UnmanagedType.BStr)] get; }
            string? CurrentAcceleratorKey { [return: MarshalAs(UnmanagedType.BStr)] get; }
            string? CurrentAccessKey { [return: MarshalAs(UnmanagedType.BStr)] get; }
            int CurrentHasKeyboardFocus { get; }
            int CurrentIsKeyboardFocusable { get; }
            int CurrentIsEnabled { get; }
            string? CurrentAutomationId { [return: MarshalAs(UnmanagedType.BStr)] get; }
            string? CurrentClassName { [return: MarshalAs(UnmanagedType.BStr)] get; }
            string? CurrentHelpText { [return: MarshalAs(UnmanagedType.BStr)] get; }
            int CurrentCulture { get; }
            int CurrentIsControlElement { get; }
            int CurrentIsContentElement { get; }
            int CurrentIsPassword { get; }
            IntPtr CurrentNativeWindowHandle { get; }
        }

        [ComImport]
        [Guid("FB377FBE-8EA6-46D5-9C73-6499642D3059")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IUIAutomationInvokePattern
        {
            void Invoke();
        }
    }
}
