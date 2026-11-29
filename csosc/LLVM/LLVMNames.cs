using System.Text;

namespace Csosc.LLVM;

/// <summary>How names and string bytes are spelled in LLVM IR.</summary>
internal static class LLVMNames
{
    /// <summary>
    /// %name or @name, quoted (%"a name") when it has characters a bare identifier can't hold.
    /// Bare identifiers may contain dots, so @Csos.Kernel.Program.Main needs no quotes.
    /// </summary>
    public static string Format(char sigil, string name)
    {
        if (name.Length == 0)
            throw new ArgumentException("an LLVM name can't be empty", nameof(name));
        return IsBare(name) ? sigil + name : $"{sigil}\"{Escape(Encoding.UTF8.GetBytes(name))}\"";
    }

    /// <summary>
    /// Bytes as they appear between the quotes of c"..." or a quoted name: printable ASCII as is,
    /// everything else, and the quote and backslash, as \XX.
    /// </summary>
    public static string Escape(ReadOnlySpan<byte> bytes)
    {
        var sb = new StringBuilder(bytes.Length);
        foreach (byte b in bytes)
        {
            if (b is >= 0x20 and < 0x7F && b != '"' && b != '\\')
                sb.Append((char)b);
            else
                sb.Append('\\').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    // [-a-zA-Z$._][-a-zA-Z$._0-9]*
    private static bool IsBare(string name)
    {
        if (char.IsAsciiDigit(name[0]))
            return false;
        foreach (char c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '$' or '.' or '_'))
                return false;
        }
        return true;
    }
}
