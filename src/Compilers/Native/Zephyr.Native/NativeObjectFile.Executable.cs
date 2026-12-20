using System;
using System.IO;

namespace Zephyr.Native;

public sealed partial class NativeObjectFile
{
    private const int HeaderSize = 64;
    private const int ProgramHeaderSize = 56;
    private const int EntryOffset = HeaderSize + 2 * ProgramHeaderSize;

    // A position-independent ELF64 image containing a single read/execute
    // segment. No interpreter, dynamic relocations, section table or imports.
    private static int WriteExecutable(BinaryWriter writer, NativeFunction function, NativeTarget target)
    {
        bool arm64 = target == NativeTarget.LinuxArm64;
        int startupSize = arm64 ? Arm64Startup.Length * 4 : X64Startup.Length;
        long length = checked(EntryOffset + startupSize + function.Code.Length);

        writer.Write(new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1 });
        writer.Write(new byte[9]);
        writer.Write((ushort)3); // ET_DYN
        writer.Write((ushort)(arm64 ? 183 : 62));
        writer.Write(1);
        writer.Write((long)EntryOffset);
        writer.Write((long)HeaderSize);
        writer.Write(0L);
        writer.Write(0);
        writer.Write((ushort)HeaderSize);
        writer.Write((ushort)ProgramHeaderSize);
        writer.Write((ushort)2);
        writer.Write(0);
        writer.Write((ushort)0);

        Segment(1, 5, length, arm64 ? 65536 : 4096); // PT_LOAD, PF_R | PF_X
        Segment(0x6474e551, 6, 0, 16); // PT_GNU_STACK, PF_R | PF_W

        if (arm64)
        {
            foreach (uint word in Arm64Startup)
            {
                writer.Write(word);
            }
        }
        else
        {
            writer.Write(X64Startup);
        }

        int kernel = checked((int)writer.BaseStream.Position);
        writer.Write(function.Code.AsSpan());
        return kernel;

        void Segment(uint kind, uint flags, long size, long alignment)
        {
            writer.Write(kind);
            writer.Write(flags);
            writer.Write(0L);
            writer.Write(0L);
            writer.Write(0L);
            writer.Write(size);
            writer.Write(size);
            writer.Write(alignment);
        }
    }

    // Pass argv[1] as a borrowed span. Exclude the trailing zero. A missing
    // or extra argument (or an unrepresentable length) returns status 64.
    private static ReadOnlySpan<uint> Arm64Startup =>
    [
        0xf94003e9, // ldr x9,[sp]
        0xf100093f, // cmp x9,#2
        0x540000e1, // b.ne usage
        0xf9400be0, // ldr x0,[sp,#16]
        0x2a1f03e1, // mov w1,wzr
        0x3861480a, // scan: ldrb w10,[x0,w1,uxtw]
        0x340000aa, // cbz w10,invoke
        0x11000421, // add w1,w1,#1
        0x36ffffa1, // tbz w1,#31,scan
        0x52800800, // usage: mov w0,#64
        0x14000002, // b finish
        0x94000004, // invoke: bl kernel
        0x52800ba8, // finish: mov w8,#93
        0xd4000001, // svc #0
        0xd4200000  // brk #0
    ];

    private static ReadOnlySpan<byte> X64Startup =>
    [
        0x48, 0x83, 0x3c, 0x24, 0x02,    // cmp qword [rsp],2
        0x75, 0x11,                      // jne usage
        0x48, 0x8b, 0x7c, 0x24, 0x10,    // mov rdi,[rsp+16]
        0x31, 0xf6,                      // xor esi,esi
        0x80, 0x3c, 0x37, 0,             // scan: cmp byte [rdi+rsi],0
        0x74, 0x0b,                      // je invoke
        0xff, 0xc6,                      // inc esi
        0x79, 0xf6,                      // jns scan
        0xbf, 0x40, 0, 0, 0,             // usage: mov edi,64
        0xeb, 0x07,                      // jmp finish
        0xe8, 0x0b, 0, 0, 0,             // invoke: call kernel
        0x89, 0xc7,                      // mov edi,eax
        0xb8, 0x3c, 0, 0, 0,             // finish: mov eax,60
        0x0f, 0x05,                      // syscall
        0x0f, 0x0b                       // ud2
    ];
}
