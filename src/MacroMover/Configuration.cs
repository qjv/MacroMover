using Dalamud.Configuration;

namespace MacroMover;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    public DateTimeOffset? RegisteredAtUtc { get; set; }

    public List<MacroSnapshot> RegisteredMacros { get; set; } = [];

    public List<HotbarReference> RegisteredHotbarRefs { get; set; } = [];

    public List<HotbarUpdateDiagnostic> LastDiagnostics { get; set; } = [];
}

[Serializable]
public sealed class MacroSnapshot
{
    public uint MacroId { get; set; }

    public string Fingerprint { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
}

[Serializable]
public sealed class HotbarReference
{
    public HotbarReferenceKind Kind { get; set; }

    public uint GroupId { get; set; }

    public uint HotbarId { get; set; }

    public uint SlotId { get; set; }

    public uint MacroId { get; set; }

    public int MacroSet { get; set; } = -1;

    public int MacroIndex { get; set; } = -1;

    public MacroCommandIdEncoding Encoding { get; set; } = MacroCommandIdEncoding.Unknown;

    public string Fingerprint { get; set; } = string.Empty;
}

public enum HotbarReferenceKind
{
    Active,
    Saved,
}

public enum MacroCommandIdEncoding
{
    Unknown,
    Global100,
    Packed256,
}

[Serializable]
public sealed class HotbarUpdateDiagnostic
{
    public HotbarReference Reference { get; set; } = new();

    public string Reason { get; set; } = string.Empty;

    public uint NewCommandId { get; set; }

    public uint? CurrentCommandId { get; set; }

    public int CurrentCommandType { get; set; }
}
