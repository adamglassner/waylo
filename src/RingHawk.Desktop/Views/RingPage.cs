using System.Windows.Controls;

namespace RingHawk.Views;

/// <summary>
/// A page in the main window. Pages listen to <see cref="Services.RingClient"/> events while they're on screen:
/// call <see cref="Listen"/> from <see cref="Attach"/>, and everything is unhooked when the page leaves.
/// </summary>
public abstract class RingPage : UserControl
{
    private readonly List<Action> _unhook = [];
    private bool _attached;

    protected RingPage()
    {
        Focusable = false;
        Loaded += (_, _) => { if (_attached) return; _attached = true; Attach(); };
        Unloaded += (_, _) =>
        {
            foreach (var u in _unhook) u();
            _unhook.Clear();
            _attached = false;
        };
    }

    /// <summary>Hook up events (with <see cref="Listen"/>) and load what the page shows.</summary>
    protected virtual void Attach() { }

    protected void Listen(Action hook, Action unhook)
    {
        hook();
        _unhook.Add(unhook);
    }

    /// <summary>Called by the top search box when this page is showing; return true if the page handled it.</summary>
    public virtual bool Search(string text) => false;
}
