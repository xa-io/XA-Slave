using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace XASlave.Services;

internal sealed class AutoSortNativeBinding
{
    private const string NovemberGameSha256 = "CEB4260B2574476ACF72E7B6105D0A4F8D1BD78B4E7CAB5D8115C453F2F39339";
    private const string NovemberClientStructsSha256 = "2D268F54FB6C75B511C349BA49B00E8D197C09FF64FF380ACABDCAE42A1F7D9B";
    private const string NovemberStableClientStructsSha256 = "28488F18AD05FDCD12373A83756EAB275C291B09C6AF061EF7F846AA06A36E29";
    private const string NovemberStableHotfixClientStructsSha256 = "FD39ED3C6D69E8292E1C458BA4688C101E63AEAB3EE2F6248852D55746FB4306";
    private const string November25GameSha256 = "7CD1FED8AC63EEF70C9E1B0F112527D05CEAE39A5DAD747FE1112C98A44E9BE6";
    private const string ClientStructs15050Sha256 = "1208DA6C5F2196BE3170207F968F36B16DC2B4E8461BD643903F4968551D5E6A";
    private const string ClientStructs15043Sha256 = "0DDD4E29488696E86E7E808E15EAF73D09F5E22A024636F04FCED18C9F9FC77F";
    private const string November25ClientStructsSha256 = "2AAF96E82FB0E68F51CEDDB6A8EFC09C5F0F69B68E3CE647DE1B95ACBDFDE6D4";
    private readonly Dictionary<nint, byte[]> proofs = new();
    private readonly Dictionary<AutoSortFunction, nint> functions = new();
    internal nint ModuleBase { get; }
    internal nint Start { get; }
    internal nint Function(AutoSortFunction function) => functions[function];

    internal unsafe AutoSortNativeBinding()
    {
        NearbyZoneNativeBinding.RequireFramework();
        var sdkHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(ItemOrderModuleSorter).Assembly.Location)));
        var module = Plugin.SigScanner.Module;
        var bytes = File.ReadAllBytes(module.FileName);
        var gameHash = Convert.ToHexString(SHA256.HashData(bytes));
        var november = (gameHash == NovemberGameSha256 && sdkHash is (NovemberClientStructsSha256 or NovemberStableClientStructsSha256 or NovemberStableHotfixClientStructsSha256))
            || (gameHash == November25GameSha256 && sdkHash is (November25ClientStructsSha256 or ClientStructs15043Sha256 or ClientStructs15050Sha256));
        if (!november)
        {
            if (sdkHash is not ("A47750CE4BE1910C8783231F398559BCCE43E4A6AE8D255351B3BBA8247D6F9D" or "98795452ED0636E3613850176310AEF1E4E8B85AE47A3E722FF2C325CF2801D2" or "F5A2C68CCECD3E199BDA572050E98902B2E7594066C95DC7826C2D4297CD0564"))
                throw new InvalidOperationException("Item sorting requires revalidated client structures.");
            if (gameHash != NearbyZoneNativeBinding.SupportedSha256)
                throw new InvalidOperationException("Item sorting requires a revalidated game build.");
        }
        using var stream = new MemoryStream(bytes, false);
        using var pe = new PEReader(stream);
        ModuleBase = module.BaseAddress;
        if (pe.PEHeaders.PEHeader?.SizeOfImage != module.ModuleMemorySize)
            throw new InvalidOperationException("Item-sort executable image changed.");
        var resolved = new Dictionary<string, nint>(StringComparer.Ordinal);
        var (startProof, ruleProof, startRva, keyRegionRva) = gameHash switch
        {
            November25GameSha256 => (Sigs.AutoSortNovember25StartCallerProof, Sigs.AutoSortNovember25RuleInstallerProof, 0x7E2CA0, 0x7E38E0),
            NovemberGameSha256 => (Sigs.AutoSortNovemberStartCallerProof, Sigs.AutoSortNovemberRuleInstallerProof, 0x7E16C0, 0x7E2300),
            _ => (Sigs.AutoSortStartCallerProof, Sigs.AutoSortRuleInstallerProof, 0x7E17B0, 0x7E23F0),
        };
        resolved.Add(startProof.Name, Resolve(pe, startProof));
        resolved.Add(ruleProof.Name, Resolve(pe, ruleProof));
        var caller = resolved["StartCaller"];
        var call = pe.GetSectionData(checked((int)(caller - ModuleBase)) + 18).GetContent(0, 5).ToArray();
        if (call[0] != 0xE8) throw new InvalidOperationException("Item-sort native start caller changed.");
        Start = caller + 23 + BinaryPrimitives.ReadInt32LittleEndian(call.AsSpan(1));
        if (Start - ModuleBase != startRva || !proofs.ContainsKey(Start))
            throw new InvalidOperationException("Item-sort start target is not the uniquely resolved proven function.");
        var installer = resolved["RuleInstaller"];
        functions.Add(AutoSortFunction.NullSentinel, 0);
        ResolveRule(pe, installer, AutoSortFunction.IdPrimary, 0x2C, keyRegionRva + 0x20);
        ResolveRule(pe, installer, AutoSortFunction.IdSecondary, 0x68, keyRegionRva + 0x190);
        ResolveRule(pe, installer, AutoSortFunction.Category, 0x38, keyRegionRva + 0x60);
        ResolveRule(pe, installer, AutoSortFunction.ItemLevel, 0x5C, keyRegionRva + 0x140);
        ResolveRule(pe, installer, AutoSortFunction.Hq, 0x8C, keyRegionRva + 0x250);
        ResolveRule(pe, installer, AutoSortFunction.Tab, 0x44, keyRegionRva + 0xD0);
        // Complete inspected key-function region, including every selected leaf body.
        Pin(pe, keyRegionRva, 0x2B0);
        RequireLayout<ItemOrderModule>(nameof(ItemOrderModule.InventorySorter), 0x48, 224);
        RequireLayout<ItemOrderModuleSorter>(nameof(ItemOrderModuleSorter.SortFunctions), 0x40, 104);
        RequireLayout<ItemOrderModuleSorter>(nameof(ItemOrderModuleSorter.SortFunctionIndex), 0x38, 104);
        RequireLayout<ItemOrderModuleSorter>(nameof(ItemOrderModuleSorter.PercentComplete), 0x3C, 104);
        RequireLayout<ItemOrderModuleSorterSortFunctionEntry>(nameof(ItemOrderModuleSorterSortFunctionEntry.FunctionPtr), 0, 16);
        RequireLayout<ItemOrderModuleSorterSortFunctionEntry>(nameof(ItemOrderModuleSorterSortFunctionEntry.Descending), 8, 16);
        Validate();
    }

    private static void RequireLayout<T>(string member, int offset, int size) where T : struct
    {
        if (Marshal.OffsetOf<T>(member).ToInt32() != offset || Marshal.SizeOf<T>() != size)
            throw new InvalidOperationException("Item-sort typed layout changed: " + member);
    }

    private nint Resolve(PEReader pe, FurnitureNativeProof definition)
    {
        var bytes = new byte[definition.Signature.Length]; var mask = new byte[bytes.Length];
        definition.Signature.Decode(bytes, mask);
        var match = -1;
        try
        {
            foreach (var section in pe.PEHeaders.SectionHeaders)
            {
                if ((section.SectionCharacteristics & SectionCharacteristics.MemExecute) == 0) continue;
                var content = pe.GetSectionData(section.VirtualAddress).GetContent(0, Math.Min(section.VirtualSize, section.SizeOfRawData));
                for (var offset = 0; offset <= content.Length - bytes.Length; offset++)
                {
                    var equal = true;
                    for (var index = 0; index < bytes.Length; index++)
                        if (mask[index] != 0 && bytes[index] != content[offset + index]) { equal = false; break; }
                    if (!equal) continue;
                    if (match >= 0) throw new InvalidOperationException("Ambiguous item-sort signature: " + definition.Name);
                    match = section.VirtualAddress + offset;
                }
            }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); CryptographicOperations.ZeroMemory(mask); }
        if (match != definition.Rva) throw new InvalidOperationException("Item-sort signature mismatch: " + definition.Name);
        var directory = pe.PEHeaders.PEHeader!.ExceptionTableDirectory;
        var records = pe.GetSectionData(directory.RelativeVirtualAddress).GetContent(0, directory.Size).ToArray();
        foreach (var (begin, end, unwind) in definition.Fragments)
        {
            var found = false;
            for (var index = 0; index + 12 <= records.Length; index += 12)
                if (BinaryPrimitives.ReadInt32LittleEndian(records.AsSpan(index)) == begin
                    && BinaryPrimitives.ReadInt32LittleEndian(records.AsSpan(index + 4)) == end
                    && BinaryPrimitives.ReadInt32LittleEndian(records.AsSpan(index + 8)) == unwind) { found = true; break; }
            if (!found || end <= begin || end - begin > 65536) throw new InvalidOperationException("Item-sort proven native extent changed.");
            Pin(pe, begin, end - begin);
        }
        return ModuleBase + match;
    }

    private void ResolveRule(PEReader pe, nint installer, AutoSortFunction function, int offset, int expected)
    {
        var at = installer + offset;
        var instruction = pe.GetSectionData(checked((int)(at - ModuleBase))).GetContent(0, 7).ToArray();
        var target = at + 7 + BinaryPrimitives.ReadInt32LittleEndian(instruction.AsSpan(3));
        if (!instruction.AsSpan(0, 3).SequenceEqual(new byte[] { 0x48, 0x8D, 0x05 }) || target - ModuleBase != expected)
            throw new InvalidOperationException("Item-sort rule function mapping changed.");
        functions.Add(function, target);
    }

    private void Pin(PEReader pe, int begin, int length)
    {
        if (!pe.PEHeaders.SectionHeaders.Any(section => (section.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0
            && begin >= section.VirtualAddress && (long)begin + length <= (long)section.VirtualAddress + Math.Min(section.VirtualSize, section.SizeOfRawData)))
            throw new InvalidOperationException("Item-sort proof is outside executable code.");
        proofs.Add(ModuleBase + begin, pe.GetSectionData(begin).GetContent(0, length).ToArray());
    }

    internal void Validate()
    {
        NearbyZoneNativeBinding.RequireFramework();
        // These addresses identify expected rule entries; XA never calls them.
        // The on-disk build/signature/layout checks above establish that mapping.
        // Live function bodies can legitimately contain Dalamud or plugin hooks.
        // Command read-back and the transaction validate the state we consume.
        if (Plugin.SigScanner.Module.BaseAddress != ModuleBase)
            throw new InvalidOperationException("The item-sort module changed.");
    }
}
