using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using RevitMCP.Shared.Diagnostics;
using static RevitMCP.Cli.Dialogs.Win32DialogNative;

namespace RevitMCP.Cli.Dialogs
{
    /// <summary>
    /// Out-of-process Windows dialog inspector and interactor for Revit modal/popup dialogs.
    /// Runs inside RevitMCP.Cli using Win32 API + native COM UI Automation (UIAutomationCore.dll)
    /// so it works even when Revit's UI thread is blocked by a modal dialog and ExternalEvent cannot fire.
    /// </summary>
    public sealed class Win32RevitDialogInspector : IRevitDialogInspector
    {
        public IReadOnlyList<RevitDialogInfo> ListDialogs(int processId, long mainWindowHandle = 0)
        {
            var results = new List<RevitDialogInfo>();
            if (processId <= 0 || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return results;
            }

            IntPtr mainHwnd = new IntPtr(mainWindowHandle);
            bool mainDisabled = mainHwnd != IntPtr.Zero && IsWindow(mainHwnd) && !IsWindowEnabled(mainHwnd);

            var candidateHandles = new List<IntPtr>();
            var seen = new HashSet<IntPtr>();

            if (mainHwnd != IntPtr.Zero && IsWindow(mainHwnd))
            {
                IntPtr lastPopup = GetLastActivePopup(mainHwnd);
                if (lastPopup != IntPtr.Zero &&
                    lastPopup != mainHwnd &&
                    IsWindowVisible(lastPopup) &&
                    GetWindowPid(lastPopup) == processId &&
                    seen.Add(lastPopup))
                {
                    candidateHandles.Add(lastPopup);
                }
            }

            EnumWindows((hWnd, _) =>
            {
                if (hWnd == mainHwnd || !IsWindowVisible(hWnd)) return true;
                if (GetWindowPid(hWnd) != processId) return true;
                if (seen.Add(hWnd)) candidateHandles.Add(hWnd);
                return true;
            }, IntPtr.Zero);

            foreach (IntPtr hWnd in candidateHandles)
            {
                if (!LooksLikeDialogWindow(hWnd, mainHwnd, mainDisabled)) continue;

                RevitDialogInfo info = InspectWindow(hWnd, processId, mainDisabled);
                if (info.Buttons.Count == 0 && info.Messages.Count == 0 && string.IsNullOrWhiteSpace(info.Title)) continue;

                results.Add(info);
            }

            return results;
        }

        public DialogActionResult ClickButton(int processId, long dialogHandle, RevitDialogButtonInfo button)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return new DialogActionResult { Success = false, Action = "click", Message = "Dialog interaction is only supported on Windows." };
            }

            IntPtr dialogHwnd = new IntPtr(dialogHandle);
            if (!IsWindow(dialogHwnd) || GetWindowPid(dialogHwnd) != processId)
            {
                return new DialogActionResult
                {
                    Success = false,
                    Action = "click",
                    Message = $"Dialog window 0x{dialogHandle:X} is no longer open or does not belong to Revit PID {processId}."
                };
            }

            if (button.WindowHandle != 0)
            {
                IntPtr btnHwnd = new IntPtr(button.WindowHandle);
                if (IsWindow(btnHwnd) && IsWindowEnabled(btnHwnd) && GetWindowPid(btnHwnd) == processId &&
                    PostMessage(btnHwnd, BM_CLICK, IntPtr.Zero, IntPtr.Zero))
                {
                    return new DialogActionResult
                    {
                        Success = true,
                        Action = "click",
                        ClickedButton = button,
                        Message = $"Clicked button '{button.Text}' (index {button.Index}) on dialog 0x{dialogHandle:X}."
                    };
                }
            }

            if (TryInvokeButtonViaUia(dialogHwnd, button.Text))
            {
                return new DialogActionResult
                {
                    Success = true,
                    Action = "click",
                    ClickedButton = button,
                    Message = $"Invoked button '{button.Text}' (index {button.Index}) via UI Automation on dialog 0x{dialogHandle:X}."
                };
            }

            return new DialogActionResult
            {
                Success = false,
                Action = "click",
                ClickedButton = button,
                Message = $"Failed to click button '{button.Text}' on dialog 0x{dialogHandle:X}."
            };
        }

        public DialogActionResult CloseDialog(int processId, long dialogHandle)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return new DialogActionResult { Success = false, Action = "close", Message = "Dialog interaction is only supported on Windows." };
            }

            IntPtr dialogHwnd = new IntPtr(dialogHandle);
            if (!IsWindow(dialogHwnd) || GetWindowPid(dialogHwnd) != processId)
            {
                return new DialogActionResult
                {
                    Success = false,
                    Action = "close",
                    Message = $"Dialog window 0x{dialogHandle:X} is no longer open or does not belong to Revit PID {processId}."
                };
            }

            bool posted = PostMessage(dialogHwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            return new DialogActionResult
            {
                Success = posted,
                Action = "close",
                Message = posted ? $"Sent WM_CLOSE to dialog 0x{dialogHandle:X}." : $"Failed to send WM_CLOSE to dialog 0x{dialogHandle:X}."
            };
        }

        private static bool LooksLikeDialogWindow(IntPtr hWnd, IntPtr mainHwnd, bool mainDisabled)
        {
            if (!GetWindowRect(hWnd, out RECT rect)) return false;
            if ((rect.Right - rect.Left) < 40 || (rect.Bottom - rect.Top) < 30) return false;

            string className = GetClassNameSafe(hWnd);
            if (string.Equals(className, "#32770", StringComparison.Ordinal)) return true;

            uint exStyle = unchecked((uint)GetWindowLongPtr(hWnd, GWL_EXSTYLE).ToInt64());
            if ((exStyle & WS_EX_TOOLWINDOW) != 0 && !mainDisabled) return false;

            IntPtr owner = GetWindow(hWnd, GW_OWNER);
            if (owner != IntPtr.Zero && (mainHwnd == IntPtr.Zero || owner == mainHwnd || mainDisabled)) return true;

            uint style = unchecked((uint)GetWindowLongPtr(hWnd, GWL_STYLE).ToInt64());
            return mainDisabled && (style & WS_POPUP) != 0;
        }

        private static RevitDialogInfo InspectWindow(IntPtr hWnd, int processId, bool mainDisabled)
        {
            string title = GetWindowTextSafe(hWnd);
            string className = GetClassNameSafe(hWnd);
            IntPtr owner = GetWindow(hWnd, GW_OWNER);

            var messages = new List<string>();
            var messageSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var buttons = new List<RevitDialogButtonInfo>();
            var buttonHwnds = new HashSet<long>();
            var buttonTexts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            EnumChildWindows(hWnd, (child, _) =>
            {
                if (!IsWindowVisible(child)) return true;

                string childClass = GetClassNameSafe(child);
                string rawText = GetWindowTextSafe(child);

                if (string.Equals(childClass, "Button", StringComparison.OrdinalIgnoreCase))
                {
                    if (IsWindowEnabled(child))
                    {
                        string normalized = DialogButtonClassifier.NormalizeButtonText(rawText);
                        if (!string.IsNullOrEmpty(normalized) && buttonHwnds.Add(child.ToInt64()))
                        {
                            buttons.Add(new RevitDialogButtonInfo
                            {
                                Index = buttons.Count,
                                Text = normalized,
                                ControlId = GetDlgCtrlID(child),
                                WindowHandle = child.ToInt64()
                            });
                            buttonTexts.Add(normalized);
                        }
                    }
                }
                else if (IsTextControlClass(childClass))
                {
                    string trimmed = rawText.Trim();
                    if (!string.IsNullOrEmpty(trimmed) &&
                        !string.Equals(trimmed, title, StringComparison.OrdinalIgnoreCase) &&
                        messageSet.Add(trimmed))
                    {
                        messages.Add(trimmed);
                    }
                }

                return true;
            }, IntPtr.Zero);

            TrySupplementWithUia(hWnd, title, messages, messageSet, buttons, buttonTexts);
            messages.RemoveAll(m => buttonTexts.Contains(DialogButtonClassifier.NormalizeButtonText(m)));

            foreach (RevitDialogButtonInfo btn in buttons)
            {
                btn.IsDangerous = DialogButtonClassifier.IsButtonDangerous(btn.Text, title, messages);
            }

            return new RevitDialogInfo
            {
                WindowHandle = hWnd.ToInt64(),
                ProcessId = processId,
                Title = title,
                ClassName = className,
                IsModal = mainDisabled || string.Equals(className, "#32770", StringComparison.Ordinal) || owner != IntPtr.Zero,
                Messages = messages,
                Buttons = buttons
            };
        }

        private static bool IsTextControlClass(string className) =>
            string.Equals(className, "Static", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(className, "Edit", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(className, "SysLink", StringComparison.OrdinalIgnoreCase) ||
            className.IndexOf("RichEdit", StringComparison.OrdinalIgnoreCase) >= 0;

        private static void TrySupplementWithUia(
            IntPtr hWnd,
            string title,
            List<string> messages,
            HashSet<string> messageSet,
            List<RevitDialogButtonInfo> buttons,
            HashSet<string> buttonTexts)
        {
            IUIAutomation? uia = null;
            IUIAutomationElement? root = null;
            IUIAutomationCondition? trueCond = null;
            IUIAutomationElementArray? elements = null;

            try
            {
                uia = (IUIAutomation)new CUIAutomation();
                root = uia.ElementFromHandle(hWnd);
                if (root == null) return;

                trueCond = uia.CreateTrueCondition();
                elements = root.FindAll(TreeScope.TreeScope_Subtree, trueCond);
                if (elements == null) return;

                int count = Math.Min(elements.Length, 250);
                for (int i = 0; i < count; i++)
                {
                    IUIAutomationElement? el = null;
                    try
                    {
                        el = elements.GetElement(i);
                        if (el == null) continue;

                        int controlType = el.CurrentControlType;
                        string name = el.CurrentName ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(name)) continue;

                        if (controlType == UIA_TextControlTypeId)
                        {
                            string trimmed = name.Trim();
                            if (!string.Equals(trimmed, title, StringComparison.OrdinalIgnoreCase) && messageSet.Add(trimmed))
                            {
                                messages.Add(trimmed);
                            }
                        }
                        else if (controlType == UIA_ButtonControlTypeId && el.CurrentIsEnabled != 0)
                        {
                            string normalized = DialogButtonClassifier.NormalizeButtonText(name);
                            if (!string.IsNullOrEmpty(normalized) && buttonTexts.Add(normalized))
                            {
                                buttons.Add(new RevitDialogButtonInfo
                                {
                                    Index = buttons.Count,
                                    Text = normalized,
                                    ControlId = 0,
                                    WindowHandle = el.CurrentNativeWindowHandle.ToInt64()
                                });
                            }
                        }
                    }
                    catch (Exception caughtEx) { ExceptionTrace.Log(nameof(Win32RevitDialogInspector), caughtEx); }
                    finally { ReleaseComObject(el); }
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log(nameof(Win32RevitDialogInspector), caughtEx); }
            finally
            {
                ReleaseComObject(elements);
                ReleaseComObject(trueCond);
                ReleaseComObject(root);
                ReleaseComObject(uia);
            }
        }

        private static bool TryInvokeButtonViaUia(IntPtr dialogHwnd, string buttonText)
        {
            IUIAutomation? uia = null;
            IUIAutomationElement? root = null;
            IUIAutomationCondition? trueCond = null;
            IUIAutomationElementArray? elements = null;

            try
            {
                uia = (IUIAutomation)new CUIAutomation();
                root = uia.ElementFromHandle(dialogHwnd);
                if (root == null) return false;

                trueCond = uia.CreateTrueCondition();
                elements = root.FindAll(TreeScope.TreeScope_Subtree, trueCond);
                if (elements == null) return false;

                string target = DialogButtonClassifier.NormalizeButtonText(buttonText);
                int count = Math.Min(elements.Length, 250);

                for (int i = 0; i < count; i++)
                {
                    IUIAutomationElement? el = null;
                    object? patternObj = null;
                    try
                    {
                        el = elements.GetElement(i);
                        if (el == null || el.CurrentControlType != UIA_ButtonControlTypeId || el.CurrentIsEnabled == 0) continue;

                        string name = DialogButtonClassifier.NormalizeButtonText(el.CurrentName);
                        if (!string.Equals(name, target, StringComparison.OrdinalIgnoreCase)) continue;

                        patternObj = el.GetCurrentPattern(UIA_InvokePatternId);
                        if (patternObj is IUIAutomationInvokePattern invokePattern)
                        {
                            invokePattern.Invoke();
                            return true;
                        }
                    }
                    catch (Exception caughtEx) { ExceptionTrace.Log(nameof(Win32RevitDialogInspector), caughtEx); }
                    finally
                    {
                        ReleaseComObject(patternObj);
                        ReleaseComObject(el);
                    }
                }
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log(nameof(Win32RevitDialogInspector), caughtEx);
                return false;
            }
            finally
            {
                ReleaseComObject(elements);
                ReleaseComObject(trueCond);
                ReleaseComObject(root);
                ReleaseComObject(uia);
            }

            return false;
        }

        private static void ReleaseComObject(object? obj)
        {
            if (obj != null && RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && Marshal.IsComObject(obj))
            {
                try { Marshal.ReleaseComObject(obj); }
                catch (Exception caughtEx) { ExceptionTrace.Log(nameof(Win32RevitDialogInspector), caughtEx); }
            }
        }

        private static int GetWindowPid(IntPtr hWnd) =>
            GetWindowThreadProcessId(hWnd, out uint pid) != 0 ? unchecked((int)pid) : 0;

        private static string GetWindowTextSafe(IntPtr hWnd)
        {
            int len = GetWindowTextLength(hWnd);
            if (len <= 0) return string.Empty;
            var sb = new StringBuilder(Math.Min(len + 1, 4096));
            int copied = GetWindowText(hWnd, sb, sb.Capacity);
            return copied > 0 ? sb.ToString() : string.Empty;
        }

        private static string GetClassNameSafe(IntPtr hWnd)
        {
            var sb = new StringBuilder(256);
            int len = GetClassName(hWnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString() : string.Empty;
        }
    }
}
