using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Zephyr.Generated;

namespace AgentCertificates;

internal static class Program
{
    public static int Main(string[] args)
    {
        Architecture architecture = RuntimeInformation.ProcessArchitecture;
        if (!(OperatingSystem.IsMacOS() && architecture == Architecture.Arm64 ||
              OperatingSystem.IsLinux() && architecture is Architecture.Arm64 or Architecture.X64))
        {
            Console.Error.WriteLine("The object was cross-compiled. Run the host on macOS Arm64, Linux Arm64 or Linux x64.");
            return args.Length == 0 ? 0 : 2;
        }

        if (args.Length == 0)
        {
            CheckAllMasks();
            return 0;
        }

        if (args.Length < 4 || !uint.TryParse(args[0], CultureInfo.InvariantCulture, out uint approved) ||
            !uint.TryParse(args[1], CultureInfo.InvariantCulture, out uint current) ||
            !byte.TryParse(args[2], CultureInfo.InvariantCulture, out byte allowed) ||
            !Array.TrueForAll(args[3..], arg => byte.TryParse(arg, CultureInfo.InvariantCulture, out _)))
        {
            Console.Error.WriteLine("Usage: AgentCertificates APPROVED_REVISION CURRENT_REVISION ALLOWED_MASK REQUEST_MASK...");
            return 2;
        }

        // All requests share a single lease for this run.
        Span<byte> review = stackalloc byte[] { 0, 42 };
        bool denied = false;
        foreach (string mask in args.AsSpan(3))
        {
            byte requested = byte.Parse(mask, CultureInfo.InvariantCulture);
            bool accepted = NativeMethods.AgentCertificates_PatchGate_TryClaim(review, approved, current, allowed, requested);
            Console.WriteLine(JsonSerializer.Serialize(new { requested, accepted, claimed = review[0] != 0, reviewer = review[1] }));
            denied |= !accepted;
        }

        return denied ? 1 : 0;
    }

    private static void CheckAllMasks()
    {
        Span<byte> review = stackalloc byte[] { 0, 42 };
        for (int allowed = 0; allowed <= byte.MaxValue; allowed++)
        {
            for (int request = 0; request <= byte.MaxValue; request++)
            {
                review[0] = 0;
                bool expected = request != 0 && (request & allowed) == request;
                Check(!NativeMethods.AgentCertificates_PatchGate_TryClaim(review, 7, 8, (byte)allowed, (byte)request));
                Check(review is [0, 42]);
                Check(NativeMethods.AgentCertificates_PatchGate_TryClaim(review, 7, 7, (byte)allowed, (byte)request) == expected);
                Check(!NativeMethods.AgentCertificates_PatchGate_TryClaim(review, 7, 7, (byte)allowed, (byte)request));
                Check(review[0] == (expected ? 1 : 0) && review[1] == 42);
            }
        }

        Console.WriteLine("Patch gate checked all 65,536 permission pairs, stale revisions and repeat attempts.");
    }

    private static void Check(bool condition)
    {
        if (!condition)
        {
            throw new InvalidOperationException("The native patch gate returned an unexpected decision or changed review data.");
        }
    }
}
