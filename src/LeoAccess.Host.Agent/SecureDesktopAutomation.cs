using System.Text;
using System.Windows.Automation;

namespace LeoAccess.Host.Agent;

/// <summary>
/// UI Automation bridge for the secure LogonUI desktop. The sign-in screen can
/// default to a PIN tile; this selects password sign-in and focuses the credential
/// field directly instead of relying on the top-level window having keyboard focus.
/// </summary>
internal static class SecureDesktopAutomation
{
    public static (bool Ok, bool Submitted, string Detail) TrySetPassword(
        IntPtr window, string password, bool wholeDesktop, bool forcePasswordMode)
    {
        var log = new StringBuilder();
        try
        {
            var optionsTried = false;
            AutomationElement? target = null;
            AutomationElement? activeRoot = null;

            for (var attempt = 0; attempt < 8 && target is null; attempt++)
            {
                AutomationElement root;
                try
                {
                    // LogonUI's hwnd-level UIA element can expose no descendants while
                    // the Winlogon desktop root does. LockApp (Default) is scoped to its
                    // hwnd so password boxes in background apps are never touched.
                    root = wholeDesktop
                        ? AutomationElement.RootElement
                        : window != IntPtr.Zero
                            ? AutomationElement.FromHandle(window)
                            : AutomationElement.RootElement;
                }
                catch
                {
                    root = AutomationElement.RootElement;
                }

                activeRoot = root;

                if (forcePasswordMode && !optionsTried)
                {
                    var options = Find(root, "Sign-in options", ControlType.Button)
                                  ?? FindById(root, "SignInOptionsButton");
                    if (options is not null)
                    {
                        Invoke(options, log);
                        Thread.Sleep(450);

                        var passwordOption = Find(root, "Password", ControlType.Button)
                                             ?? Find(root, "Password", ControlType.ListItem)
                                             ?? Find(root, "Password", ControlType.RadioButton)
                                             ?? Find(root, "Use password", ControlType.Button);
                        if (passwordOption is not null)
                        {
                            Invoke(passwordOption, log);
                            Thread.Sleep(550);
                        }

                        optionsTried = true;
                    }
                }

                var edits = root.FindAll(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
                foreach (AutomationElement edit in edits)
                {
                    try
                    {
                        log.Append(
                            $"[edit name='{edit.Current.Name}' id='{edit.Current.AutomationId}' " +
                            $"pw={edit.Current.IsPassword} enabled={edit.Current.IsEnabled}]");
                        if (target is null && edit.Current.IsPassword && edit.Current.IsEnabled)
                            target = edit;
                    }
                    catch
                    {
                        // Keep inspecting the remaining edits.
                    }
                }

                if (target is null)
                {
                    log.Append($"[retry {attempt}]");
                    Thread.Sleep(500);
                }
            }

            if (target is null)
            {
                Dump(AutomationElement.RootElement, log);
                return (false, false, "no password edit " + log);
            }

            target.SetFocus();
            if (!TrySetValue(target, string.Empty, log)
                || !TrySetValue(target, password, log))
            {
                return (false, false, "no ValuePattern; field focused " + log);
            }

            var submitted = TryInvokeSubmit(activeRoot ?? AutomationElement.RootElement, log);
            return (true, submitted, (submitted ? "password set and submitted " : "password set ") + log);
        }
        catch (Exception ex)
        {
            return (false, false, ex.GetType().Name + ": " + ex.Message + " " + log);
        }
    }

    private static bool TrySetValue(AutomationElement element, string value, StringBuilder log)
    {
        try
        {
            if (!element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
                || pattern is not ValuePattern valuePattern)
                return false;

            valuePattern.SetValue(value);
            return true;
        }
        catch (Exception ex)
        {
            log.Append($"[set-value failed {ex.GetType().Name}]");
            return false;
        }
    }

    private static bool TryInvokeSubmit(AutomationElement root, StringBuilder log)
    {
        try
        {
            var buttons = root.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            foreach (AutomationElement button in buttons)
            {
                string name;
                string automationId;
                try
                {
                    name = button.Current.Name ?? string.Empty;
                    automationId = button.Current.AutomationId ?? string.Empty;
                }
                catch
                {
                    continue;
                }

                log.Append($"[button name='{name}' id='{automationId}']");
                if (name.Equals("Submit", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Sign in", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Next", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Go", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Continue", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("→", StringComparison.Ordinal)
                    || automationId.Contains("Submit", StringComparison.OrdinalIgnoreCase)
                    || automationId.Contains("Continue", StringComparison.OrdinalIgnoreCase))
                {
                    if (button.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern)
                        && pattern is InvokePattern invokePattern)
                    {
                        invokePattern.Invoke();
                        log.Append($"[submitted '{name}']");
                        return true;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            log.Append($"[submit failed {ex.GetType().Name}]");
        }

        return false;
    }

    private static AutomationElement? Find(AutomationElement root, string name, ControlType type)
    {
        try
        {
            return root.FindFirst(
                TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.NameProperty, name),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, type)));
        }
        catch
        {
            return null;
        }
    }

    private static AutomationElement? FindById(AutomationElement root, string automationId)
    {
        try
        {
            return root.FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
        }
        catch
        {
            return null;
        }
    }

    private static void Invoke(AutomationElement element, StringBuilder log)
    {
        try
        {
            if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern)
                && pattern is InvokePattern invokePattern)
            {
                invokePattern.Invoke();
                log.Append($"[invoked '{element.Current.Name}']");
            }
            else
            {
                element.SetFocus();
                log.Append($"[focused '{element.Current.Name}']");
            }
        }
        catch (Exception ex)
        {
            log.Append($"[invoke '{element.Current.Name}' failed {ex.GetType().Name}]");
        }
    }

    private static void Dump(AutomationElement root, StringBuilder log)
    {
        try
        {
            var all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
            var count = 0;
            foreach (AutomationElement element in all)
            {
                if (count++ >= 30)
                    break;

                try
                {
                    log.Append(
                        $"[{element.Current.ControlType.ProgrammaticName.Replace("ControlType.", string.Empty)} " +
                        $"name='{element.Current.Name}' id='{element.Current.AutomationId}']");
                }
                catch
                {
                    // Ignore elements that disappear during enumeration.
                }
            }
        }
        catch
        {
            // Diagnostics only.
        }
    }
}
