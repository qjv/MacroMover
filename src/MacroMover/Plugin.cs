using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System.Security.Cryptography;
using System.Text;

namespace MacroMover;

public sealed unsafe class Plugin : IDalamudPlugin
{
    private const string CommandName = "/mm";
    private const int MacroCountPerSet = 100;

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commandManager;
    private readonly IChatGui chatGui;
    private readonly IPluginLog log;
    private readonly Configuration configuration;

    private string lastResult = "Register macro state, move macros, then update hotbars.";

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IChatGui chatGui,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.commandManager = commandManager;
        this.chatGui = chatGui;
        this.log = log;
        this.configuration = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        this.pluginInterface.UiBuilder.Draw += this.Draw;
        this.pluginInterface.UiBuilder.OpenConfigUi += this.OpenConfigUi;
        this.pluginInterface.UiBuilder.OpenMainUi += this.OpenConfigUi;
        this.commandManager.AddHandler(CommandName, new CommandInfo(this.OnCommand)
        {
            HelpMessage = "MacroMover: /mm register, /mm update, /mm status.",
            ShowInHelp = true,
        });
    }

    public void Dispose()
    {
        this.commandManager.RemoveHandler(CommandName);
        this.pluginInterface.UiBuilder.Draw -= this.Draw;
        this.pluginInterface.UiBuilder.OpenConfigUi -= this.OpenConfigUi;
        this.pluginInterface.UiBuilder.OpenMainUi -= this.OpenConfigUi;
    }

    private void OnCommand(string command, string arguments)
    {
        var args = arguments.Trim();
        if (args.Equals("register", StringComparison.OrdinalIgnoreCase))
        {
            this.RegisterState();
            return;
        }

        if (args.Equals("update", StringComparison.OrdinalIgnoreCase))
        {
            this.UpdateHotbars();
            return;
        }

        if (args.Equals("report", StringComparison.OrdinalIgnoreCase))
        {
            this.WriteReport();
            return;
        }

        this.PrintInfo(this.GetStatusText());
    }

    private void OpenConfigUi()
    {
        this.lastResult = this.GetStatusText();
    }

    private void Draw()
    {
        var addon = GetMacroAddon();
        if (addon == null || addon->RootNode == null || addon->RootNode->Color.A == 0)
            return;

        ushort width = 0;
        ushort height = 0;
        addon->GetSize(&width, &height, false);
        if (width == 0)
            width = 560;

        var x = addon->GetX() + (width / 2f) - 150f;
        var y = Math.Max(0, addon->GetY() - 34f);
        ImGui.SetNextWindowPos(new(x, y), ImGuiCond.Always);
        ImGui.SetNextWindowSize(new(300, 32), ImGuiCond.Always);
        ImGui.SetNextWindowBgAlpha(0f);

        const ImGuiWindowFlags flags =
            ImGuiWindowFlags.NoDecoration |
            ImGuiWindowFlags.NoMove |
            ImGuiWindowFlags.NoSavedSettings |
            ImGuiWindowFlags.NoFocusOnAppearing |
            ImGuiWindowFlags.NoNav |
            ImGuiWindowFlags.NoBackground;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new System.Numerics.Vector2(0, 0));
        if (!ImGui.Begin("###MacroMoverMacroOverlay", flags))
        {
            ImGui.End();
            ImGui.PopStyleVar();
            return;
        }

        if (ImGui.Button("Register state", new(140, 0)))
            this.RegisterState();

        ImGui.SameLine();
        if (ImGui.Button("Update hotbars", new(140, 0)))
            this.UpdateHotbars();

        ImGui.End();
        ImGui.PopStyleVar();
    }

    private void RegisterState()
    {
        var macroModule = RaptureMacroModule.Instance();
        var hotbarModule = RaptureHotbarModule.Instance();
        if (macroModule == null || hotbarModule == null)
        {
            this.PrintError("Macro or hotbar module unavailable.");
            return;
        }

        var macros = ReadMacroState(macroModule);
        var refs = ReadHotbarReferences(hotbarModule, macros);
        this.configuration.RegisteredMacros = macros;
        this.configuration.RegisteredHotbarRefs = refs;
        this.configuration.RegisteredAtUtc = DateTimeOffset.UtcNow;
        this.SaveConfiguration();

        this.PrintInfo($"Registered {macros.Count} macro(s) and {refs.Count} hotbar macro reference(s).");
    }

    private void UpdateHotbars()
    {
        if (this.configuration.RegisteredMacros.Count == 0)
        {
            this.PrintError("No registered state. Open the macro window and press Register state first.");
            return;
        }

        var macroModule = RaptureMacroModule.Instance();
        var hotbarModule = RaptureHotbarModule.Instance();
        if (macroModule == null || hotbarModule == null)
        {
            this.PrintError("Macro or hotbar module unavailable.");
            return;
        }

        var currentMacros = ReadMacroState(macroModule);
        var mapping = BuildMacroMoveMap(this.configuration.RegisteredMacros, currentMacros, out var ambiguous, out var missing);
        var currentByFingerprint = currentMacros
            .GroupBy(macro => macro.Fingerprint)
            .Where(group => group.Select(macro => macro.MacroId).Distinct().Count() == 1)
            .ToDictionary(group => group.Key, group => group.First());
        var updated = ApplyHotbarUpdates(hotbarModule, this.configuration.RegisteredHotbarRefs, mapping, currentByFingerprint, out var diagnostics);
        this.configuration.LastDiagnostics = diagnostics;

        if (updated > 0)
        {
            hotbarModule->ReloadAllMacroSlots();
            hotbarModule->SaveFile(false);
        }

        this.SaveConfiguration();
        this.PrintInfo($"Updated {updated} hotbar slot(s). Moves: {mapping.Count}. Ambiguous macros skipped: {ambiguous}. Missing macros skipped: {missing}.");
    }

    private static List<MacroSnapshot> ReadMacroState(RaptureMacroModule* macroModule)
    {
        var result = new List<MacroSnapshot>();
        for (var set = 0; set <= 1; set++)
        {
            var macros = set == 0 ? macroModule->Individual : macroModule->Shared;
            for (var index = 0; index < macros.Length && index < MacroCountPerSet; index++)
            {
                var macro = macros[index];
                if (!macro.IsNotEmpty())
                    continue;

                var macroId = ToMacroId(set, index);
                result.Add(new MacroSnapshot
                {
                    MacroId = macroId,
                    Fingerprint = FingerprintMacro(macro),
                    Name = macro.Name.ToString(),
                });
            }
        }

        return result;
    }

    private static List<HotbarReference> ReadHotbarReferences(RaptureHotbarModule* hotbarModule, IReadOnlyList<MacroSnapshot> macros)
    {
        var macrosById = macros.ToDictionary(macro => macro.MacroId);
        var result = new List<HotbarReference>();
        for (uint hotbarId = 0; hotbarId < hotbarModule->Hotbars.Length; hotbarId++)
        {
            var hotbar = hotbarModule->Hotbars[(int)hotbarId];
            var slots = hotbar.Slots;
            for (uint slotId = 0; slotId < slots.Length; slotId++)
            {
                var slot = slots[(int)slotId];
                if (slot.CommandType == RaptureHotbarModule.HotbarSlotType.Macro)
                    result.Add(CreateHotbarReference(HotbarReferenceKind.Active, 0, hotbarId, slotId, slot.CommandId, macrosById));
            }
        }

        for (uint groupId = 0; groupId < hotbarModule->SavedHotbars.Length; groupId++)
        {
            var group = hotbarModule->SavedHotbars[(int)groupId];
            var hotbars = group.Hotbars;
            for (uint hotbarId = 0; hotbarId < hotbars.Length; hotbarId++)
            {
                var slots = hotbars[(int)hotbarId].Slots;
                for (uint slotId = 0; slotId < slots.Length; slotId++)
                {
                    var slot = slots[(int)slotId];
                    if (slot.CommandType == RaptureHotbarModule.HotbarSlotType.Macro)
                        result.Add(CreateHotbarReference(HotbarReferenceKind.Saved, groupId, hotbarId, slotId, slot.CommandId, macrosById));
                }
            }
        }

        return result;
    }

    private static HotbarReference CreateHotbarReference(
        HotbarReferenceKind kind,
        uint groupId,
        uint hotbarId,
        uint slotId,
        uint commandId,
        IReadOnlyDictionary<uint, MacroSnapshot> macrosById)
    {
        var reference = new HotbarReference
        {
            Kind = kind,
            GroupId = groupId,
            HotbarId = hotbarId,
            SlotId = slotId,
            MacroId = commandId,
        };

        if (TryDecodeMacroCommandId(commandId, macrosById, out var set, out var index, out var encoding, out var macro))
        {
            reference.MacroSet = set;
            reference.MacroIndex = index;
            reference.Encoding = encoding;
            reference.Fingerprint = macro.Fingerprint;
        }

        return reference;
    }

    private static Dictionary<uint, uint> BuildMacroMoveMap(
        IReadOnlyList<MacroSnapshot> registered,
        IReadOnlyList<MacroSnapshot> current,
        out int ambiguous,
        out int missing)
    {
        var registeredCountsByFingerprint = registered
            .GroupBy(macro => macro.Fingerprint)
            .ToDictionary(group => group.Key, group => group.Select(macro => macro.MacroId).Distinct().Count());
        var currentByFingerprint = current
            .GroupBy(macro => macro.Fingerprint)
            .ToDictionary(group => group.Key, group => group.Select(macro => macro.MacroId).Distinct().ToList());
        var mapping = new Dictionary<uint, uint>();
        ambiguous = 0;
        missing = 0;

        foreach (var macro in registered)
        {
            if (registeredCountsByFingerprint.TryGetValue(macro.Fingerprint, out var registeredCount) && registeredCount > 1)
            {
                ambiguous++;
                continue;
            }

            if (!currentByFingerprint.TryGetValue(macro.Fingerprint, out var currentIds) || currentIds.Count == 0)
            {
                missing++;
                continue;
            }

            if (currentIds.Count > 1)
            {
                ambiguous++;
                continue;
            }

            var newId = currentIds[0];
            if (newId != macro.MacroId)
                mapping[macro.MacroId] = newId;
        }

        return mapping;
    }

    private static int ApplyHotbarUpdates(
        RaptureHotbarModule* hotbarModule,
        IReadOnlyList<HotbarReference> refs,
        IReadOnlyDictionary<uint, uint> mapping,
        IReadOnlyDictionary<string, MacroSnapshot> currentByFingerprint,
        out List<HotbarUpdateDiagnostic> diagnostics)
    {
        diagnostics = [];
        var updated = 0;
        foreach (var reference in refs)
        {
            uint newMacroCommandId;
            if (reference.Encoding != MacroCommandIdEncoding.Unknown && currentByFingerprint.TryGetValue(reference.Fingerprint, out var currentMacro))
                newMacroCommandId = EncodeMacroCommandId(currentMacro.MacroId, reference.Encoding);
            else if (!mapping.TryGetValue(reference.MacroId, out newMacroCommandId))
            {
                diagnostics.Add(new HotbarUpdateDiagnostic { Reference = reference, Reason = "No move mapping for reference." });
                continue;
            }

            if (newMacroCommandId == reference.MacroId)
            {
                diagnostics.Add(new HotbarUpdateDiagnostic { Reference = reference, Reason = "Macro did not move.", NewCommandId = newMacroCommandId });
                continue;
            }

            if (reference.Kind == HotbarReferenceKind.Active)
            {
                var slot = hotbarModule->GetSlotById(reference.HotbarId, reference.SlotId);
                if (slot == null)
                {
                    diagnostics.Add(new HotbarUpdateDiagnostic { Reference = reference, Reason = "Active slot pointer was null.", NewCommandId = newMacroCommandId });
                    continue;
                }

                if (slot->CommandType is not RaptureHotbarModule.HotbarSlotType.Macro and not RaptureHotbarModule.HotbarSlotType.Empty)
                {
                    diagnostics.Add(new HotbarUpdateDiagnostic { Reference = reference, Reason = "Active slot is now a non-macro action; skipped.", NewCommandId = newMacroCommandId, CurrentCommandId = slot->CommandId, CurrentCommandType = (int)slot->CommandType });
                    continue;
                }

                hotbarModule->SetAndSaveSlot(reference.HotbarId, reference.SlotId, RaptureHotbarModule.HotbarSlotType.Macro, newMacroCommandId, false, true);
                diagnostics.Add(new HotbarUpdateDiagnostic { Reference = reference, Reason = "Updated active slot.", NewCommandId = newMacroCommandId, CurrentCommandId = slot->CommandId, CurrentCommandType = (int)slot->CommandType });
                updated++;
                continue;
            }

            if (reference.GroupId >= hotbarModule->SavedHotbars.Length)
            {
                diagnostics.Add(new HotbarUpdateDiagnostic { Reference = reference, Reason = "Saved group out of range.", NewCommandId = newMacroCommandId });
                continue;
            }

            var group = hotbarModule->SavedHotbars[(int)reference.GroupId];
            if (reference.HotbarId >= group.Hotbars.Length)
            {
                diagnostics.Add(new HotbarUpdateDiagnostic { Reference = reference, Reason = "Saved hotbar out of range.", NewCommandId = newMacroCommandId });
                continue;
            }

            var hotbar = group.Hotbars[(int)reference.HotbarId];
            if (reference.SlotId >= hotbar.Slots.Length)
            {
                diagnostics.Add(new HotbarUpdateDiagnostic { Reference = reference, Reason = "Saved slot out of range.", NewCommandId = newMacroCommandId });
                continue;
            }

            ref var savedSlot = ref hotbar.Slots[(int)reference.SlotId];
            if (savedSlot.CommandType is not RaptureHotbarModule.HotbarSlotType.Macro and not RaptureHotbarModule.HotbarSlotType.Empty)
            {
                diagnostics.Add(new HotbarUpdateDiagnostic { Reference = reference, Reason = "Saved slot is now a non-macro action; skipped.", NewCommandId = newMacroCommandId, CurrentCommandId = savedSlot.CommandId, CurrentCommandType = (int)savedSlot.CommandType });
                continue;
            }

            savedSlot.CommandType = RaptureHotbarModule.HotbarSlotType.Macro;
            savedSlot.CommandId = newMacroCommandId;
            diagnostics.Add(new HotbarUpdateDiagnostic { Reference = reference, Reason = "Updated saved slot.", NewCommandId = newMacroCommandId, CurrentCommandId = savedSlot.CommandId, CurrentCommandType = (int)savedSlot.CommandType });
            updated++;
        }

        return updated;
    }

    private static uint ToMacroId(int set, int index)
    {
        return (uint)((set * MacroCountPerSet) + index);
    }

    private static bool TryDecodeMacroCommandId(
        uint commandId,
        IReadOnlyDictionary<uint, MacroSnapshot> macrosById,
        out int set,
        out int index,
        out MacroCommandIdEncoding encoding,
        out MacroSnapshot macro)
    {
        set = -1;
        index = -1;
        encoding = MacroCommandIdEncoding.Unknown;
        macro = null!;

        if (commandId >= 256)
        {
            var highPackedSet = 1;
            var highPackedIndex = (int)(commandId - 256u);
            var highPackedId = ToMacroId(highPackedSet, highPackedIndex);
            if (highPackedIndex is >= 0 and < MacroCountPerSet && macrosById.TryGetValue(highPackedId, out var highPackedMacro))
            {
                set = highPackedSet;
                index = highPackedIndex;
                encoding = MacroCommandIdEncoding.Packed256;
                macro = highPackedMacro;
                return true;
            }
        }

        var globalSet = commandId >= MacroCountPerSet ? 1 : 0;
        var globalIndex = (int)(commandId % MacroCountPerSet);
        var globalId = ToMacroId(globalSet, globalIndex);
        if (globalIndex < MacroCountPerSet && macrosById.TryGetValue(globalId, out var globalMacro))
        {
            set = globalSet;
            index = globalIndex;
            encoding = MacroCommandIdEncoding.Global100;
            macro = globalMacro;
            return true;
        }

        var packedSet = commandId >= 256 ? 1 : 0;
        var packedIndex = (int)(commandId - (packedSet * 256u));
        var packedId = ToMacroId(packedSet, packedIndex);
        if (packedIndex is >= 0 and < MacroCountPerSet && macrosById.TryGetValue(packedId, out var packedMacro))
        {
            set = packedSet;
            index = packedIndex;
            encoding = MacroCommandIdEncoding.Packed256;
            macro = packedMacro;
            return true;
        }

        return false;
    }

    private static uint EncodeMacroCommandId(uint macroId, MacroCommandIdEncoding encoding)
    {
        var set = macroId >= MacroCountPerSet ? 1u : 0u;
        var index = macroId % MacroCountPerSet;
        return encoding switch
        {
            MacroCommandIdEncoding.Packed256 => (set * 256u) + index,
            _ => (set * MacroCountPerSet) + index,
        };
    }

    private static string FingerprintMacro(RaptureMacroModule.Macro macro)
    {
        var builder = new StringBuilder();
        builder.Append(macro.IconId).Append('|').Append(macro.MacroIconRowId).Append('|').Append(macro.Name.ToString()).Append('\n');
        foreach (var line in macro.Lines)
            builder.Append(line.ToString()).Append('\n');

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(bytes);
    }

    private static AtkUnitBase* GetMacroAddon()
    {
        var stage = AtkStage.Instance();
        if (stage == null || stage->RaptureAtkUnitManager == null)
            return null;

        return stage->RaptureAtkUnitManager->GetAddonByName("Macro");
    }

    private string GetStatusText()
    {
        return this.configuration.RegisteredAtUtc is null
            ? "No macro state registered."
            : $"Registered {this.configuration.RegisteredMacros.Count} macro(s), {this.configuration.RegisteredHotbarRefs.Count} hotbar reference(s) at {this.configuration.RegisteredAtUtc:HH:mm:ss}.";
    }

    private void WriteReport()
    {
        var path = Path.Combine(this.pluginInterface.ConfigDirectory.FullName, "macromover-report.txt");
        Directory.CreateDirectory(this.pluginInterface.ConfigDirectory.FullName);

        var builder = new StringBuilder();
        builder.AppendLine("MacroMover report");
        builder.AppendLine($"Generated: {DateTimeOffset.Now:O}");
        builder.AppendLine(this.GetStatusText());
        builder.AppendLine();

        var macroModule = RaptureMacroModule.Instance();
        var currentMacros = macroModule == null ? [] : ReadMacroState(macroModule);
        var mapping = BuildMacroMoveMap(this.configuration.RegisteredMacros, currentMacros, out var ambiguous, out var missing);
        builder.AppendLine($"Current detected moves: {mapping.Count}. Ambiguous: {ambiguous}. Missing: {missing}.");
        foreach (var (oldId, newId) in mapping.OrderBy(pair => pair.Key))
            builder.AppendLine($"MOVE {oldId} -> {newId}");
        builder.AppendLine();

        builder.AppendLine("Registered hotbar macro references");
        foreach (var reference in this.configuration.RegisteredHotbarRefs.OrderBy(reference => reference.Kind).ThenBy(reference => reference.GroupId).ThenBy(reference => reference.HotbarId).ThenBy(reference => reference.SlotId))
        {
            builder.AppendLine(
                $"{reference.Kind} group={reference.GroupId} hotbar={reference.HotbarId} slot={reference.SlotId} commandId={reference.MacroId} " +
                $"decoded={reference.Encoding} set={reference.MacroSet} index={reference.MacroIndex} fingerprint={reference.Fingerprint}");
        }

        builder.AppendLine();
        builder.AppendLine("Registered macros");
        foreach (var macro in this.configuration.RegisteredMacros.OrderBy(macro => macro.MacroId))
            builder.AppendLine($"{macro.MacroId}: {macro.Name} {macro.Fingerprint}");

        builder.AppendLine();
        builder.AppendLine("Last update diagnostics");
        foreach (var diagnostic in this.configuration.LastDiagnostics.Take(300))
        {
            var reference = diagnostic.Reference;
            builder.AppendLine(
                $"{diagnostic.Reason} {reference.Kind} group={reference.GroupId} hotbar={reference.HotbarId} slot={reference.SlotId} " +
                $"oldCommand={reference.MacroId} newCommand={diagnostic.NewCommandId} currentCommand={diagnostic.CurrentCommandId?.ToString() ?? "n/a"} currentType={diagnostic.CurrentCommandType} " +
                $"decoded={reference.Encoding} set={reference.MacroSet} index={reference.MacroIndex}");
        }

        File.WriteAllText(path, builder.ToString());
        this.PrintInfo($"Report written to {path}.");
    }

    private void PrintInfo(string message)
    {
        this.lastResult = message;
        this.chatGui.Print($"[MacroMover] {message}");
    }

    private void PrintError(string message)
    {
        this.lastResult = message;
        this.chatGui.PrintError($"[MacroMover] {message}");
    }

    private void SaveConfiguration()
    {
        this.pluginInterface.SavePluginConfig(this.configuration);
    }
}
