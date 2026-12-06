using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace PressInsert.App.Infrastructure;

/// <summary>
/// Transparent <see cref="ContentControl"/> wrapper that guarantees a container element
/// is always exposed in the UI Automation Control View with its <c>AutomationId</c>.
/// </summary>
public sealed class AutomationGroupControl : ContentControl
{
    public AutomationGroupControl()
    {
        Focusable = false;
        IsTabStop = false;
    }

    protected override AutomationPeer OnCreateAutomationPeer() =>
        new AutomationGroupPeer(this);

    private sealed class AutomationGroupPeer(AutomationGroupControl owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() =>
            AutomationControlType.Group;

        protected override bool IsControlElementCore() => true;

        protected override bool IsContentElementCore() => true;
    }
}

/// <summary>
/// <see cref="Button"/> subclass whose UIA <see cref="ButtonAutomationPeer"/> exposes its literal text
/// (including underscores such as <c>--intro_a</c>) without WPF stripping <c>_</c> as an access-key mnemonic.
/// </summary>
public sealed class LiteralTextButton : Button
{
    protected override AutomationPeer OnCreateAutomationPeer() =>
        new LiteralTextButtonPeer(this);

    private sealed class LiteralTextButtonPeer(LiteralTextButton owner) : ButtonAutomationPeer(owner)
    {
        protected override string GetNameCore()
        {
            var explicitName = AutomationProperties.GetName(Owner);
            if (!string.IsNullOrEmpty(explicitName))
            {
                return explicitName;
            }
            return ((Button)Owner).Content?.ToString() ?? base.GetNameCore();
        }
    }
}
