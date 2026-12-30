namespace RingHawk.Models;

/// <summary>Every section of RingHawk, in sidebar order (matches the RingHawk mockup's Hawkline sidebar).</summary>
public static class ModuleCatalog
{
    public static readonly ModuleInfo Home = new()
    {
        Key = "chats", Title = "Chats", Glyph = "\uE8BD",
        Tagline = "Your conversations with family and friends.",
    };

    public static readonly IReadOnlyList<ModuleInfo> Sidebar =
    [
        Home,
        new() { Key = "calls", Title = "Calls", Glyph = "\uE717", Tagline = "Voice and video calls, and your call history." },
        new() { Key = "contacts", Title = "Contacts", Glyph = "\uE716", Tagline = "The people you talk to, and whether they're around." },
        new() { Key = "meetings", Title = "Meetings", Glyph = "\uE714", Tagline = "Group video calls you can plan ahead." },
        new() { Key = "voicemail", Title = "Voicemail", Glyph = "\uE720", Tagline = "Messages people leave when you miss a call." },
    ];

    public static ModuleInfo? Find(string key) => Sidebar.FirstOrDefault(m => m.Key == key);
}
