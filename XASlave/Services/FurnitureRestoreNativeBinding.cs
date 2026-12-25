using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace XASlave.Services;

// Resolved addresses precede diagnostic RVA checks. No alternate-client/RVA fallback.
// Construction validates disk/live bodies and layouts but issues no housing action.
internal sealed unsafe class FurnitureRestoreNativeBinding
{
    private const string November25GameSha256 = "7CD1FED8AC63EEF70C9E1B0F112527D05CEAE39A5DAD747FE1112C98A44E9BE6";
    private const string ClientStructs15050Sha256 = "1208DA6C5F2196BE3170207F968F36B16DC2B4E8461BD643903F4968551D5E6A";
    private const string ClientStructs15043Sha256 = "0DDD4E29488696E86E7E808E15EAF73D09F5E22A024636F04FCED18C9F9FC77F";
    private const string November25ClientStructsSha256 = "2AAF96E82FB0E68F51CEDDB6A8EFC09C5F0F69B68E3CE647DE1B95ACBDFDE6D4";
    private const string NovemberGameSha256 = "CEB4260B2574476ACF72E7B6105D0A4F8D1BD78B4E7CAB5D8115C453F2F39339";
    private const string NovemberClientStructsSha256 = "2D268F54FB6C75B511C349BA49B00E8D197C09FF64FF380ACABDCAE42A1F7D9B";
    private const string NovemberStableClientStructsSha256 = "28488F18AD05FDCD12373A83756EAB275C291B09C6AF061EF7F846AA06A36E29";
    // Only Prepare touches this field, on the framework thread. The worker reads
    // files/metadata and acquires BCL cache references without reading entries.
    // Each batch receives separate observer ownership state.
    private static Task<FurnitureRestoreNativeBinding>? preparation;
    // Reloaded disables its reverse wrapper, not the game's entry jump. Retain
    // only prefixes previously installed by this plugin and successfully disabled.
    // Framework-thread access only; this is never populated from arbitrary bytes.
    private readonly Dictionary<nint, byte[]> retired;
    private readonly Dictionary<nint, Dictionary<nint, byte[]>> retiredPaths;

    private static Dictionary<nint, Dictionary<nint, byte[]>> GetRetiredPaths(string gameHash)
    {
        var domain = AppDomain.CurrentDomain;
        var key = "XASlave.FurnitureRestore.RetiredPaths.v2." + gameHash;
        lock (domain)
        {
            var saved = domain.GetData(key);
            if (saved is Dictionary<nint, Dictionary<nint, byte[]>> existing) return existing;
            if (saved != null) throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("S0BC2A3BE236B6660"), originalMessageText => new InvalidOperationException(originalMessageText));
            var created = new Dictionary<nint, Dictionary<nint, byte[]>>();
            domain.SetData(key, created);
            return created;
        }
    }

    private static Dictionary<nint, byte[]> GetRetiredProofs(string gameHash)
    {
        // Plugin statics disappear on reload; Reloaded's inactive native entries
        // survive. Store only BCL values so this does not root a plugin assembly,
        // delegate, service or game object. This state dies with the game process.
        var domain = AppDomain.CurrentDomain;
        var key = "XASlave.FurnitureRestore.RetiredPrefixes.v1." + gameHash;
        lock (domain)
        {
            var saved = domain.GetData(key);
            if (saved is Dictionary<nint, byte[]> existing) return existing;
            if (saved != null) throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("SCBE7DDB34EFB9E53"), originalMessageText => new InvalidOperationException(originalMessageText));
            var created = new Dictionary<nint, byte[]>();
            domain.SetData(key, created);
            return created;
        }
    }
    private readonly Dictionary<string, nint> functions = new(StringComparer.Ordinal);
    private readonly Dictionary<nint, byte[]> proofs = new();
    private readonly Dictionary<nint, byte[]> installed = new();
    private readonly Dictionary<nint, Dictionary<nint, byte[]>> forwarding = new();
    private readonly Dictionary<nint, Dictionary<nint, byte[]>> installedPaths = new();
    private readonly Dictionary<nint, Dictionary<nint, byte[]>> originals = new();
    private readonly List<(nint Address, nint Expected)> tables = [];
    internal nint ModuleBase { get; }
    internal nint AgentTable { get; }
    internal nint IndoorListenerTable { get; }
    internal nint OutdoorListenerTable { get; }
    internal nint Function(string name) => functions[name];

    internal static void Prepare()
    {
        NearbyZoneNativeBinding.RequireFramework();
        if (preparation != null) return;
        var module = Plugin.SigScanner.Module;
        var fileName = module.FileName;
        var moduleBase = module.BaseAddress;
        var moduleSize = module.ModuleMemorySize;
        var sdkPath = typeof(HousingManager).Assembly.Location;
        preparation = Task.Run(() => new FurnitureRestoreNativeBinding(fileName, moduleBase, moduleSize, sdkPath));
    }

    internal static FurnitureRestoreNativeBinding CreatePrepared()
    {
        Prepare();
        // Never block Draw/Update on disk hashing or signature scanning.
        if (!preparation!.IsCompleted)
            throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("S64F99FF98B4B7C29"), originalMessageText => new InvalidOperationException(originalMessageText));
        var source = preparation.GetAwaiter().GetResult();
        var result = new FurnitureRestoreNativeBinding(source);
        result.Validate();
        return result;
    }

    private FurnitureRestoreNativeBinding(FurnitureRestoreNativeBinding source)
    {
        retired = source.retired; retiredPaths = source.retiredPaths;
        ModuleBase = source.ModuleBase; AgentTable = source.AgentTable;
        IndoorListenerTable = source.IndoorListenerTable; OutdoorListenerTable = source.OutdoorListenerTable;
        foreach (var entry in source.functions) functions.Add(entry.Key, entry.Value);
        foreach (var entry in source.proofs) proofs.Add(entry.Key, entry.Value);
        tables.AddRange(source.tables);
    }

    private FurnitureRestoreNativeBinding(string fileName, nint moduleBase, int moduleSize, string sdkPath)
    {
        var sdkHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(sdkPath)));
        var bytes = File.ReadAllBytes(fileName);
        var gameHash = Convert.ToHexString(SHA256.HashData(bytes));
        var november = gameHash == NovemberGameSha256 && sdkHash is (NovemberClientStructsSha256 or NovemberStableClientStructsSha256)
            || gameHash == November25GameSha256 && sdkHash is (November25ClientStructsSha256 or ClientStructs15043Sha256 or ClientStructs15050Sha256);
        if (!november)
        {
            if (sdkHash is not ("A47750CE4BE1910C8783231F398559BCCE43E4A6AE8D255351B3BBA8247D6F9D" or "98795452ED0636E3613850176310AEF1E4E8B85AE47A3E722FF2C325CF2801D2" or "F5A2C68CCECD3E199BDA572050E98902B2E7594066C95DC7826C2D4297CD0564"))
                throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("S0625ED9E9FD24A0D"), originalMessageText => new InvalidOperationException(originalMessageText));
            if (gameHash != NearbyZoneNativeBinding.SupportedSha256)
                throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("S6F84A5B869A10CBD"), originalMessageText => new InvalidOperationException(originalMessageText));
        }
        // Retired hook ownership remains isolated by the exact admitted image.
        // Preserve the old keys for October reloads and use distinct November keys.
        retired = GetRetiredProofs(gameHash); retiredPaths = GetRetiredPaths(gameHash);
        using var stream = new MemoryStream(bytes, false);
        using var pe = new PEReader(stream);
        ModuleBase = moduleBase;
        if (pe.PEHeaders.PEHeader?.SizeOfImage != moduleSize)
            throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("S95ECACEAEAC1B26A"), originalMessageText => new InvalidOperationException(originalMessageText));
        var november25 = gameHash == November25GameSha256;
        void ResolveProfile(FurnitureNativeProof october, FurnitureNativeProof november3, FurnitureNativeProof november25Proof)
            => Resolve(pe, november25 ? november25Proof : november ? november3 : october);

        ResolveProfile(Sigs.FurnitureRestoreInventoryRestoreProof, Sigs.FurnitureRestoreNovemberInventoryRestoreProof, Sigs.FurnitureRestoreNovember25InventoryRestoreProof);
        ResolveProfile(Sigs.FurnitureRestoreStorageRestoreProof, Sigs.FurnitureRestoreNovemberStorageRestoreProof, Sigs.FurnitureRestoreNovember25StorageRestoreProof);
        ResolveProfile(Sigs.FurnitureRestoreIndoorInventoryProof, Sigs.FurnitureRestoreNovemberIndoorInventoryProof, Sigs.FurnitureRestoreNovember25IndoorInventoryProof);
        ResolveProfile(Sigs.FurnitureRestoreOutdoorInventoryProof, Sigs.FurnitureRestoreNovemberOutdoorInventoryProof, Sigs.FurnitureRestoreNovember25OutdoorInventoryProof);
        ResolveProfile(Sigs.FurnitureRestoreIndoorStorageProof, Sigs.FurnitureRestoreNovemberIndoorStorageProof, Sigs.FurnitureRestoreNovember25IndoorStorageProof);
        ResolveProfile(Sigs.FurnitureRestoreIndoorDecisionProof, Sigs.FurnitureRestoreNovemberIndoorDecisionProof, Sigs.FurnitureRestoreNovember25IndoorDecisionProof);
        ResolveProfile(Sigs.FurnitureRestoreOutdoorDecisionProof, Sigs.FurnitureRestoreNovemberOutdoorDecisionProof, Sigs.FurnitureRestoreNovember25OutdoorDecisionProof);
        ResolveProfile(Sigs.FurnitureRestoreWarningOpenProof, Sigs.FurnitureRestoreNovemberWarningOpenProof, Sigs.FurnitureRestoreNovember25WarningOpenProof);
        ResolveProfile(Sigs.FurnitureRestoreIndoorPlacedSizeProof, Sigs.FurnitureRestoreNovemberIndoorPlacedSizeProof, Sigs.FurnitureRestoreNovember25IndoorPlacedSizeProof);
        ResolveProfile(Sigs.FurnitureRestoreOutdoorSizeProof, Sigs.FurnitureRestoreNovemberOutdoorSizeProof, Sigs.FurnitureRestoreNovember25OutdoorSizeProof);
        ResolveProfile(Sigs.FurnitureRestoreIndoorStoredSizeProof, Sigs.FurnitureRestoreNovemberIndoorStoredSizeProof, Sigs.FurnitureRestoreNovember25IndoorStoredSizeProof);
        ResolveProfile(Sigs.FurnitureRestoreCurrentHouseProof, Sigs.FurnitureRestoreNovemberCurrentHouseProof, Sigs.FurnitureRestoreNovember25CurrentHouseProof);
        ResolveProfile(Sigs.FurnitureRestoreAgentConstructorProof, Sigs.FurnitureRestoreNovemberAgentConstructorProof, Sigs.FurnitureRestoreNovember25AgentConstructorProof);
        ResolveProfile(Sigs.FurnitureRestoreCountProducerProof, Sigs.FurnitureRestoreNovemberCountProducerProof, Sigs.FurnitureRestoreNovember25CountProducerProof);

        RequireBranch(pe, Function("InventoryRestore") + 12, 1, 5, Function("OutdoorInventory"));
        RequireBranch(pe, Function("InventoryRestore") + 24, 2, 6, Function("IndoorInventory"));
        RequireBranch(pe, Function("StorageRestore") + 0x99, 1, 5, Function("IndoorStorage"));
        var (agentTableRva, updaterRva, indoorTableRva, outdoorTableRva) = gameHash switch
        {
            November25GameSha256 => (0x22DC3A0, 0x1721F60, 0x21DC6A0, 0x21DC638),
            NovemberGameSha256 => (0x22D2608, 0x1721160, 0x21D2A30, 0x21D29C8),
            _ => (0x22CF978, 0x1721240, 0x21CFEC0, 0x21CFE58),
        };
        var constructor = Function("AgentConstructor");
        var lea = pe.GetSectionData(checked((int)(constructor - ModuleBase)) + 0x2B).GetContent(0, 7).ToArray();
        if (!lea.AsSpan(0, 3).SequenceEqual(new byte[] { 0x48, 0x8D, 0x05 }))
            throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("S61E6DF14B71A38CD"), originalMessageText => new InvalidOperationException(originalMessageText));
        AgentTable = constructor + 0x32 + BinaryPrimitives.ReadInt32LittleEndian(lea.AsSpan(3));
        if (AgentTable - ModuleBase != agentTableRva) throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("SFF0D897FD78DA6E4"), originalMessageText => new InvalidOperationException(originalMessageText));
        var updater = ResolveTableEntry(pe, AgentTable, 7);
        if (updater - ModuleBase != updaterRva) throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("S53FA04E3B57CF133"), originalMessageText => new InvalidOperationException(originalMessageText));
        Pin(pe, checked((int)(updater - ModuleBase)), 0x33);
        RequireBranch(pe, updater + 0x2E, 1, 5, Function("CountProducer"));
        IndoorListenerTable = FindReceiverTable(pe, Function("IndoorDecision"), indoorTableRva);
        OutdoorListenerTable = FindReceiverTable(pe, Function("OutdoorDecision"), outdoorTableRva);

        RequireOffset<HousingManager>(nameof(HousingManager.CurrentTerritory), 0);
        RequireOffset<HousingManager>(nameof(HousingManager.OutdoorTerritory), 8);
        RequireOffset<HousingManager>(nameof(HousingManager.IndoorTerritory), 16);
        RequireOffset<IndoorTerritory>(nameof(IndoorTerritory.HouseId), 0x125D0);
        RequireOffset<OutdoorTerritory>(nameof(OutdoorTerritory.HouseId), 0x125D0);
        RequireOffset<OutdoorTerritory>(nameof(OutdoorTerritory.HouseUnit), 0x125D8);
        RequireOffset<IndoorTerritory.IndoorTerritoryUIEventListener>(nameof(IndoorTerritory.IndoorTerritoryUIEventListener.InventoryItem), 24);
        RequireOffset<IndoorTerritory.IndoorTerritoryUIEventListener>(nameof(IndoorTerritory.IndoorTerritoryUIEventListener.AddonId), 32);
        RequireOffset<AgentInterface>(nameof(AgentInterface.AddonId), 32);
        if ((int)AgentId.Housing != 120 || sizeof(HousingManager) != 232 || sizeof(InventoryItem) != 72)
            throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("S24A616B021D226A3"), originalMessageText => new InvalidOperationException(originalMessageText));
    }

    private static void RequireOffset<T>(string field, int expected) where T : struct
    {
        // ClientStructs uses explicit CLR layouts, including nested types that the
        // interop marshaler cannot represent. Read that layout metadata directly;
        // never ask Marshal.OffsetOf to marshal the entire housing territory.
        var type = typeof(T);
        var offset = type.GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?.GetCustomAttribute<FieldOffsetAttribute>();
        if (type.StructLayoutAttribute?.Value != LayoutKind.Explicit || offset == null || offset.Value != expected)
            throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Format("S1BD8C401C5004293" , type.Name, field), originalMessageText => new InvalidOperationException(originalMessageText));
    }

    private void Resolve(PEReader pe, FurnitureNativeProof definition)
    {
        var pattern = new byte[definition.Signature.Length]; var mask = new byte[pattern.Length];
        definition.Signature.Decode(pattern, mask);
        var match = -1;
        try
        {
            foreach (var section in pe.PEHeaders.SectionHeaders)
            {
                if ((section.SectionCharacteristics & SectionCharacteristics.MemExecute) == 0) continue;
                var data = pe.GetSectionData(section.VirtualAddress).GetContent(0, Math.Min(section.VirtualSize, section.SizeOfRawData));
                for (var offset = 0; offset <= data.Length - pattern.Length; offset++)
                {
                    var equal = true;
                    for (var index = 0; index < pattern.Length; index++)
                        if (mask[index] != 0 && pattern[index] != data[offset + index]) { equal = false; break; }
                    if (!equal) continue;
                    if (match >= 0) throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Format("S0B9292BAC73409D4" , definition.Name), originalMessageText => new InvalidOperationException(originalMessageText));
                    match = section.VirtualAddress + offset;
                }
            }
        }
        finally { CryptographicOperations.ZeroMemory(pattern); CryptographicOperations.ZeroMemory(mask); }
        if (match != definition.Rva) throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Format("S4111CA47135C2D24" , definition.Name), originalMessageText => new InvalidOperationException(originalMessageText));
        functions.Add(definition.Name, ModuleBase + match);
        var directory = pe.PEHeaders.PEHeader!.ExceptionTableDirectory;
        var records = pe.GetSectionData(directory.RelativeVirtualAddress).GetContent(0, directory.Size).ToArray();
        foreach (var (begin, end, unwind) in definition.Fragments)
        {
            var found = false; var overlapping = false;
            for (var index = 0; index + 12 <= records.Length; index += 12)
            {
                var otherBegin = BinaryPrimitives.ReadInt32LittleEndian(records.AsSpan(index));
                var otherEnd = BinaryPrimitives.ReadInt32LittleEndian(records.AsSpan(index + 4));
                if (otherBegin < end && otherEnd > begin) overlapping = true;
                if (otherBegin == begin && otherEnd == end && BinaryPrimitives.ReadInt32LittleEndian(records.AsSpan(index + 8)) == unwind)
                    found = true;
            }
            if (begin < match || end <= begin || end - begin > 65536 || (unwind == 0 ? overlapping : !found))
                throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Format("SE8327069E4BD992A" , definition.Name), originalMessageText => new InvalidOperationException(originalMessageText));
            Pin(pe, begin, end - begin);
        }
    }

    private void Pin(PEReader pe, int begin, int length)
    {
        if (!pe.PEHeaders.SectionHeaders.Any(section => (section.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0
            && begin >= section.VirtualAddress && (long)begin + length <= (long)section.VirtualAddress + Math.Min(section.VirtualSize, section.SizeOfRawData)))
            throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("S54E3CDBFACB47359"), originalMessageText => new InvalidOperationException(originalMessageText));
        proofs.Add(ModuleBase + begin, pe.GetSectionData(begin).GetContent(0, length).ToArray());
    }

    private void RequireBranch(PEReader pe, nint instruction, int displacementOffset, int length, nint expected)
    {
        var data = pe.GetSectionData(checked((int)(instruction - ModuleBase))).GetContent(0, length).ToArray();
        if ((displacementOffset == 1 ? data[0] is not (0xE8 or 0xE9) : data[0] != 0x0F || data[1] != 0x85)
            || instruction + length + BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(displacementOffset)) != expected)
            throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("S6B280B5D327A7E4F"), originalMessageText => new InvalidOperationException(originalMessageText));
    }

    private nint ResolveTableEntry(PEReader pe, nint table, int slot)
    {
        var value = BinaryPrimitives.ReadUInt64LittleEndian(pe.GetSectionData(checked((int)(table - ModuleBase)) + slot * 8).GetContent(0, 8).AsSpan());
        var rva = checked((int)(value - pe.PEHeaders.PEHeader!.ImageBase));
        var address = ModuleBase + rva;
        tables.Add((table + slot * 8, address)); return address;
    }

    private nint FindReceiverTable(PEReader pe, nint receiver, int reviewedRva)
    {
        var expected = pe.PEHeaders.PEHeader!.ImageBase + (ulong)(receiver - ModuleBase);
        var match = -1;
        foreach (var section in pe.PEHeaders.SectionHeaders)
        {
            if ((section.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0) continue;
            var data = pe.GetSectionData(section.VirtualAddress).GetContent(0, Math.Min(section.VirtualSize, section.SizeOfRawData)).ToArray();
            for (var offset = 0; offset <= data.Length - 8; offset += 8)
            {
                if (BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(offset)) != expected) continue;
                if (match >= 0) throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("S9608BEDE1EDD4753"), originalMessageText => new InvalidOperationException(originalMessageText));
                match = section.VirtualAddress + offset;
            }
        }
        if (match != reviewedRva) throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("S43C998D34C0361E3"), originalMessageText => new InvalidOperationException(originalMessageText));
        tables.Add((ModuleBase + match, receiver)); return ModuleBase + match;
    }

    internal void Validate()
    {
        NearbyZoneNativeBinding.RequireFramework();
        foreach (var (address, proof) in proofs)
        {
            var actual = NearbyZoneNativeBinding.Read(address, proof.Length);
            if (installed.TryGetValue(address, out var prefix))
            {
                if (!actual.AsSpan(0, prefix.Length).SequenceEqual(prefix) || !actual.AsSpan(prefix.Length).SequenceEqual(proof.AsSpan(prefix.Length)))
                    throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("S2FB6C5A7D6D8E25E"), originalMessageText => new InvalidOperationException(originalMessageText));
                if (installedPaths.TryGetValue(address, out var dependencies))
                    foreach (var (location, expected) in dependencies)
                        if (!NearbyZoneNativeBinding.Read(location, expected.Length).AsSpan().SequenceEqual(expected))
                            throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("S9BC2B8BF9DB5F678"), originalMessageText => new InvalidOperationException(originalMessageText));
            }
            else if (!actual.AsSpan().SequenceEqual(proof)
                && !HasVerifiedRetirement(address, actual, proof)
                && !HasVerifiedForwarding(address, proof))
                throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Format("S66009413CD962CD6" , address - ModuleBase), originalMessageText => new InvalidOperationException(originalMessageText));
        }
        foreach (var (address, expected) in tables)
            if (ReadPointer(address) != expected) throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("SE06E94728B7118FD"), originalMessageText => new InvalidOperationException(originalMessageText));
    }

    internal void RecordInstalled(string name)
    {
        var address = Function(name);
        if (installed.ContainsKey(address)) throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("S2F38ED8BD96C3B63"), originalMessageText => new InvalidOperationException(originalMessageText));
        var previous = forwarding.GetValueOrDefault(address) ?? retiredPaths.GetValueOrDefault(address);
        var dependencies = new Dictionary<nint, byte[]>();
        if (previous != null)
        {
            foreach (var entry in previous)
                if (entry.Key != address) dependencies.Add(entry.Key, entry.Value);
        }
        if (!originals.TryGetValue(address, out var originalProof)) throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Key("SBF81FDAB3D3FBC81"), originalMessageText => new InvalidOperationException(originalMessageText));
        foreach (var entry in originalProof) dependencies[entry.Key] = entry.Value;
        installedPaths.Add(address, dependencies);
        installed.Add(address, NearbyZoneNativeBinding.Read(address, Math.Min(32, proofs[address].Length)));
        forwarding.Remove(address);
        Validate();
    }

    internal void RecordOriginal(string name, nint original)
    {
        NearbyZoneNativeBinding.RequireFramework();
        var address = Function(name);
        if (!FurnitureRestoreForwardingProof.TryCaptureOriginal(address, NearbyZoneNativeBinding.Read(address, Math.Min(32, proofs[address].Length)), original, out var snapshot))
            throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Format("S6494624BE339E7AB" , name), originalMessageText => new InvalidOperationException(originalMessageText));
        originals.Add(address, snapshot);
    }

    private bool HasVerifiedForwarding(nint address, byte[] proof)
    {
        if (!forwarding.TryGetValue(address, out var snapshots))
        {
            var name = functions.FirstOrDefault(entry => entry.Value == address).Key;
            if (name == null || !FurnitureRestoreForwardingProof.TryCapture(name, address, proof, out snapshots)) return false;
            forwarding.Add(address, snapshots);
            Plugin.Log.Information("[AutoRestoreFurniture] Verified inactive forwarding path for {Function}; continuing after plugin reload.", name);
        }
        // The header alone is insufficient: a wrapper may be changed or enabled.
        // Recheck every code span and indirect pointer read by the proof.
        foreach (var (location, expected) in snapshots)
            if (!NearbyZoneNativeBinding.Read(location, expected.Length).AsSpan().SequenceEqual(expected)) return false;
        return true;
    }

    private bool HasVerifiedRetirement(nint address, byte[] actual, byte[] proof)
    {
        if (!retired.TryGetValue(address, out var prefix) || !MatchesPrefix(actual, proof, prefix)
            || !retiredPaths.TryGetValue(address, out var snapshots) || snapshots.Count == 0) return false;
        foreach (var (location, expected) in snapshots)
            if (!NearbyZoneNativeBinding.Read(location, expected.Length).AsSpan().SequenceEqual(expected)) return false;
        return true;
    }
    private static bool MatchesPrefix(byte[] actual, byte[] proof, byte[] prefix)
        => actual.AsSpan(0, prefix.Length).SequenceEqual(prefix)
            && actual.AsSpan(prefix.Length).SequenceEqual(proof.AsSpan(prefix.Length));

    internal void RetireInstalled(string name)
    {
        NearbyZoneNativeBinding.RequireFramework();
        var address = Function(name);
        // Called only after the gate is deactivated and Reloaded Disable succeeds.
        // Check the already-recorded bytes; never adopt a newly observed patch.
        if (!installed.TryGetValue(address, out var prefix)) return;
        var proof = proofs[address];
        var actual = NearbyZoneNativeBinding.Read(address, proof.Length);
        if (!actual.AsSpan().SequenceEqual(proof) && !MatchesPrefix(actual, proof, prefix))
            throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Format("S228382111C5B434F" , name), originalMessageText => new InvalidOperationException(originalMessageText));
        if (actual.AsSpan().SequenceEqual(proof))
        {
            retired.Remove(address); retiredPaths.Remove(address);
            installed.Remove(address); installedPaths.Remove(address);
            return;
        }
        if (!originals.TryGetValue(address, out var originalProof)
            || !FurnitureRestoreForwardingProof.TryCaptureDisabledWrapper(address, prefix, originalProof.Keys.Single(), out var snapshots))
            throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Format("SE6F73B82EC46B55C" , name), originalMessageText => new InvalidOperationException(originalMessageText));
        if (installedPaths.TryGetValue(address, out var dependencies))
        {
            foreach (var (location, expected) in dependencies)
            {
                if (!NearbyZoneNativeBinding.Read(location, expected.Length).AsSpan().SequenceEqual(expected))
                    throw global::XASlave.Localization.UiMessage.CreateException(global::XASlave.Localization.UiMessage.Format("S5F83F79AF7AF14F9" , name), originalMessageText => new InvalidOperationException(originalMessageText));
                snapshots[location] = expected;
            }
        }
        retired[address] = prefix;
        retiredPaths[address] = snapshots;
        installed.Remove(address);
        installedPaths.Remove(address);
    }
    internal static nint ReadPointer(nint address) { NearbyZoneNativeBinding.RequireReadable(address, 8); return Marshal.ReadIntPtr(address); }
    internal static ulong ReadUlong(nint address) { NearbyZoneNativeBinding.RequireReadable(address, 8); return unchecked((ulong)Marshal.ReadInt64(address)); }
    internal static uint ReadUInt(nint address) { NearbyZoneNativeBinding.RequireReadable(address, 4); return unchecked((uint)Marshal.ReadInt32(address)); }
    internal static byte ReadByte(nint address) { NearbyZoneNativeBinding.RequireReadable(address, 1); return Marshal.ReadByte(address); }

    internal byte ReadSize(bool exterior, ulong estate, bool stored)
    {
        Validate();
        if (exterior) return ((delegate* unmanaged<byte, byte>)Function("OutdoorSize"))((byte)estate);
        return stored ? ((delegate* unmanaged<ulong, byte>)Function("IndoorStoredSize"))(estate)
            : ((delegate* unmanaged<byte>)Function("IndoorPlacedSize"))();
    }
}
