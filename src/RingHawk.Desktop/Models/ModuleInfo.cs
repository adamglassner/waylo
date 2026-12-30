using System.ComponentModel;

namespace RingHawk.Models;

/// <summary>Describes one section of the app. Drives the sidebar.</summary>
public sealed class ModuleInfo : INotifyPropertyChanged
{
    public required string Key { get; init; }
    public required string Title { get; init; }
    /// <summary>Segoe Fluent / MDL2 icon glyph.</summary>
    public required string Glyph { get; init; }
    public string Tagline { get; init; } = "";
    public string Description { get; init; } = "";
    public string PrimaryAction { get; init; } = "Add";
    public string[] Features { get; init; } = [];
    public string[] Kpis { get; init; } = [];
    public string[] Columns { get; init; } = [];
    /// <summary>Small heading shown above this item in the sidebar ("ACCOUNT").</summary>
    public string Section { get; init; } = "";
    /// <summary>Everything in RingHawk is built now; kept so a future section can start as "coming soon".</summary>
    public bool IsComingSoon { get; init; }

    private int _badge;
    /// <summary>Count shown on the sidebar item (unread messages, requests, missed calls, new voicemail).</summary>
    public int Badge
    {
        get => _badge;
        set
        {
            if (_badge == value) return;
            _badge = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Badge)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BadgeText)));
        }
    }
    public string BadgeText => _badge > 99 ? "99+" : _badge.ToString();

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
}
