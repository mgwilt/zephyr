using System.IO;
using System.Linq;
using System.Text;

namespace Zephyr.Native;

public sealed partial class NativeObjectFile
{
    private static int WriteMachO(BinaryWriter writer, NativeFunction[] functions)
    {
        const int CommandsSize = 152 + 24 + 24 + 80;
        const int TextOffset = 32 + CommandsSize;
        int textSize = functions.Sum(f => f.Code.Length);
        int symtab = Align(TextOffset + textSize);
        int strtab = symtab + functions.Length * 16;
        var strings = new StringTable();
        int[] names = functions.Select(f => strings.Add("_" + f.Symbol)).ToArray();

        void FixedName(string name) => writer.Write(Encoding.ASCII.GetBytes(name.PadRight(16, '\0')));

        // mach_header_64, CPU_TYPE_ARM64, MH_OBJECT
        writer.Write(0xFEEDFACFu);
        writer.Write(0x0100000C);
        writer.Write(0);
        writer.Write(1);
        writer.Write(4);
        writer.Write(CommandsSize);
        writer.Write(0L);

        // LC_SEGMENT_64 with one __TEXT,__text section
        writer.Write(0x19);
        writer.Write(152);
        FixedName("");
        writer.Write(0L);
        writer.Write((long)textSize);
        writer.Write((long)TextOffset);
        writer.Write((long)textSize);
        writer.Write(5);
        writer.Write(5);
        writer.Write(1);
        writer.Write(0);
        FixedName("__text");
        FixedName("__TEXT");
        writer.Write(0L);
        writer.Write((long)textSize);
        writer.Write(TextOffset);
        writer.Write(2);
        writer.Write(0L);
        writer.Write(0x80000400u);
        writer.Write(new byte[12]);

        // LC_BUILD_VERSION, macOS 11 or later
        writer.Write(0x32);
        writer.Write(24);
        writer.Write(1);
        writer.Write(11 << 16);
        writer.Write(0L);

        // LC_SYMTAB and LC_DYSYMTAB. All symbols are externally defined.
        writer.Write(2);
        writer.Write(24);
        writer.Write(symtab);
        writer.Write(functions.Length);
        writer.Write(strtab);
        writer.Write(Align(strings.Size));
        writer.Write(0xB);
        writer.Write(80);
        writer.Write(new byte[12]);
        writer.Write(functions.Length);
        writer.Write(functions.Length);
        writer.Write(new byte[52]);

        foreach (NativeFunction function in functions)
        {
            writer.Write(function.Code.AsSpan());
        }

        Pad(writer);
        long address = 0;
        for (int i = 0; i < functions.Length; i++)
        {
            writer.Write(names[i]);
            writer.Write((byte)0x0F); // N_SECT | N_EXT
            writer.Write((byte)1);
            writer.Write((ushort)0);
            writer.Write(address);
            address += functions[i].Code.Length;
        }

        strings.Write(writer);
        Pad(writer);
        return TextOffset;
    }
}
