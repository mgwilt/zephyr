using System.IO;
using System.Linq;

namespace Zephyr.Native;

public sealed partial class NativeObjectFile
{
    private static int WriteElf(BinaryWriter writer, NativeFunction[] functions, NativeTarget target)
    {
        const int TextOffset = 64;
        const int SymbolSize = 24;
        var strings = new StringTable();
        int code = strings.Add(".text");
        int symbols = strings.Add(".symtab");
        int names = strings.Add(".strtab");
        int stack = strings.Add(".note.GNU-stack");
        bool arm64 = target == NativeTarget.LinuxArm64;
        int mapping = arm64 ? strings.Add("$x.0") : 0;
        int firstGlobal = arm64 ? 2 : 1;
        int[] exports = functions.Select(f => strings.Add(f.Symbol)).ToArray();
        int textSize = functions.Sum(f => f.Code.Length);
        int symtab = Align(TextOffset + textSize);
        int strtab = symtab + (functions.Length + firstGlobal) * SymbolSize;
        int sections = Align(strtab + strings.Size);

        // ELF64, little endian, ET_REL, no program headers.
        writer.Write(new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1 });
        writer.Write(new byte[9]);
        writer.Write((ushort)1);
        writer.Write((ushort)(arm64 ? 183 : 62)); // EM_AARCH64 or EM_X86_64
        writer.Write(1);
        writer.Write(0L);
        writer.Write(0L);
        writer.Write((long)sections);
        writer.Write(0);
        writer.Write((ushort)64);
        writer.Write(0);
        writer.Write((ushort)64);
        writer.Write((ushort)5);
        writer.Write((ushort)3);

        foreach (NativeFunction function in functions)
        {
            writer.Write(function.Code.AsSpan());
        }

        Pad(writer);
        writer.Write(new byte[SymbolSize]);
        if (arm64)
        {
            Symbol(mapping, 0, 0, 0);
        }

        long offset = 0;
        for (int i = 0; i < functions.Length; i++)
        {
            int size = functions[i].Code.Length;
            Symbol(exports[i], 0x12, offset, size);
            offset += size;
        }

        strings.Write(writer);
        Pad(writer);
        writer.Write(new byte[64]);
        Section(code, 1, 6, TextOffset, textSize, arm64 ? 4 : 1);
        Section(symbols, 2, 0, symtab, strtab - symtab, 8, link: 3, info: firstGlobal, entrySize: SymbolSize);
        Section(names, 3, 0, strtab, strings.Size, 1);
        Section(stack, 1, 0, sections, 0, 1);
        return TextOffset;

        void Symbol(int name, byte info, long value, long length)
        {
            writer.Write(name);
            writer.Write(info);
            writer.Write((byte)0);
            writer.Write((ushort)1);
            writer.Write(value);
            writer.Write(length);
        }

        void Section(int name, int type, long flags, long fileOffset, long size, long alignment,
            int link = 0, int info = 0, long entrySize = 0)
        {
            writer.Write(name);
            writer.Write(type);
            writer.Write(flags);
            writer.Write(0L);
            writer.Write(fileOffset);
            writer.Write(size);
            writer.Write(link);
            writer.Write(info);
            writer.Write(alignment);
            writer.Write(entrySize);
        }
    }
}
