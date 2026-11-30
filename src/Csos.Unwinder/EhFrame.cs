using System.Runtime.InteropServices;
using Csos.Runtime;

namespace Csos.Unwinder;

/// <summary>What a function's CIE and FDE in .eh_frame say about it.</summary>
internal unsafe struct FrameInfo
{
    public nuint FunctionStart;
    public nuint FunctionEnd;
    public byte* Lsda;
    public void* Personality;
    public nuint CodeAlignment;
    public nint DataAlignment;
    public int ReturnAddressRegister;
    /// <summary>How the FDE's addresses are encoded (DW_CFA_set_loc's too).</summary>
    public byte AddressEncoding;
    /// <summary>How the FDE's LSDA address is encoded; Omit if it has none.</summary>
    public byte LsdaEncoding;
    public bool HasAugmentationData;
    /// <summary>
    /// The CIE says 'S': the function is an interrupt (or signal) entry, whose caller was
    /// interrupted rather than calling it, so the caller's IP is where it was, not a return address.
    /// </summary>
    public bool IsSignalFrame;
    /// <summary>The CIE's instructions: the rules at the start of every function it covers.</summary>
    public byte* CieInstructions;
    public byte* CieInstructionsEnd;
    /// <summary>The FDE's: how the rules change through the function.</summary>
    public byte* FdeInstructions;
    public byte* FdeInstructionsEnd;
}

/// <summary>
/// Finds functions' unwind information: their FDE in .eh_frame (each with the CIE it shares
/// with others), through the sorted table in .eh_frame_hdr that the linker builds
/// (ld.lld --eh-frame-hdr).
/// </summary>
internal static unsafe class EhFrame
{
    // The start of .eh_frame_hdr, which the linker script names. C# can't declare an external
    // variable, so it's declared as a function, whose address is the symbol's.
    [DllImport("*", EntryPoint = "__eh_frame_hdr_start")]
    private static extern void HeaderStart();

    /// <summary>The unwind information of the function with the code address; false if there's none.</summary>
    public static bool Find(nuint pc, FrameInfo* info)
    {
        byte* header = (byte*)(delegate*<void>)&HeaderStart;
        if (header[0] != 1)
            return false;
        byte frameEncoding = header[1];
        byte countEncoding = header[2];
        byte tableEncoding = header[3];
        byte* p = header + 4;
        Dwarf.ReadEncoded(&p, frameEncoding, (nuint)header); // .eh_frame's address: not needed
        nuint count = Dwarf.ReadEncoded(&p, countEncoding, (nuint)header);
        // The table is pairs of (function start, FDE address), relative to the header; lld
        // writes them as 4-byte offsets.
        if (count == 0 || tableEncoding != (Dwarf.DataRelative | Dwarf.SData4))
            return false;
        int* table = (int*)p;

        // The last function starting at or before pc.
        nuint low = 0;
        nuint high = count;
        while (high - low > 1)
        {
            nuint middle = (low + high) / 2;
            if (Entry(header, table, 2 * middle) <= pc)
                low = middle;
            else
                high = middle;
        }
        if (Entry(header, table, 2 * low) > pc)
            return false;
        return ReadFde((byte*)Entry(header, table, 2 * low + 1), pc, info);
    }

    private static nuint Entry(byte* header, int* table, nuint index) => (nuint)((nint)header + table[index]);

    /// <summary>Reads an FDE and its CIE; false if it doesn't cover pc, or uses what csos doesn't support.</summary>
    private static bool ReadFde(byte* fde, nuint pc, FrameInfo* info)
    {
        byte* p = fde;
        nuint length = (nuint)Dwarf.ReadBytes(&p, 4);
        if (length == 0xFFFFFFFF)
            return false; // 64-bit DWARF
        byte* end = p + length;
        byte* cie = p - (nint)(uint)Dwarf.ReadBytes(&p, 4);
        if (!ReadCie(cie, info))
            return false;

        info->FunctionStart = Dwarf.ReadEncoded(&p, info->AddressEncoding, 0);
        // The length has the format, but isn't relative to anything.
        info->FunctionEnd = info->FunctionStart + Dwarf.ReadValue(&p, (byte)(info->AddressEncoding & 0x0F));
        if (pc < info->FunctionStart || pc >= info->FunctionEnd)
            return false;
        if (info->HasAugmentationData)
        {
            // The LSDA's address, if the CIE says FDEs have one.
            nuint augmentationLength = Dwarf.ReadULeb128(&p);
            byte* augmentationEnd = p + augmentationLength;
            info->Lsda = (byte*)Dwarf.ReadEncoded(&p, info->LsdaEncoding, 0);
            p = augmentationEnd;
        }
        info->FdeInstructions = p;
        info->FdeInstructionsEnd = end;
        return true;
    }

    /// <summary>Reads a CIE: what's common to the FDEs that point to it.</summary>
    private static bool ReadCie(byte* cie, FrameInfo* info)
    {
        byte* p = cie;
        nuint length = (nuint)Dwarf.ReadBytes(&p, 4);
        if (length == 0xFFFFFFFF)
            return false;
        byte* end = p + length;
        p += 4; // the CIE id: 0
        byte version = *p++;
        byte* augmentation = p;
        while (*p != 0)
            p++;
        p++;
        info->CodeAlignment = Dwarf.ReadULeb128(&p);
        info->DataAlignment = Dwarf.ReadSLeb128(&p);
        info->ReturnAddressRegister = version == 1 ? *p++ : (int)Dwarf.ReadULeb128(&p);
        info->AddressEncoding = Dwarf.AbsolutePointer;
        info->LsdaEncoding = Dwarf.Omit;
        info->Lsda = null;
        info->Personality = null;
        // With a 'z', the CIE (and each FDE) has augmentation data, which the other letters describe.
        info->HasAugmentationData = augmentation[0] == (byte)'z';
        if (info->HasAugmentationData)
        {
            nuint augmentationLength = Dwarf.ReadULeb128(&p);
            byte* augmentationEnd = p + augmentationLength;
            for (byte* a = augmentation + 1; *a != 0; a++)
            {
                switch (*a)
                {
                    case (byte)'L':
                        info->LsdaEncoding = *p++;
                        break;
                    case (byte)'R':
                        info->AddressEncoding = *p++;
                        break;
                    case (byte)'P':
                        byte encoding = *p++;
                        info->Personality = (void*)Dwarf.ReadEncoded(&p, encoding, 0);
                        break;
                    case (byte)'S':
                        info->IsSignalFrame = true;
                        break;
                    case (byte)'B': // AArch64's branch target identification
                        break;
                    default:
                        return false;
                }
            }
            p = augmentationEnd;
        }
        else if (augmentation[0] != 0)
        {
            return false;
        }
        info->CieInstructions = p;
        info->CieInstructionsEnd = end;
        return true;
    }
}
