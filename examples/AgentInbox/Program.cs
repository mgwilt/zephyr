using System;
using System.Collections.Generic;
using System.IO;

namespace AgentInbox;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args is ["--stdin"])
        {
            using Stream input = Console.OpenStandardInput();
            var inbox = new Inbox(item => Console.WriteLine(item));
            Span<byte> chunk = stackalloc byte[1024];
            int received;
            while ((received = input.Read(chunk)) > 0)
            {
                inbox.Append(chunk[..received]);
            }

            inbox.Complete();
            return 0;
        }

        if (args.Length != 0)
        {
            Console.Error.WriteLine("Usage: AgentInbox [--stdin]");
            return 2;
        }

        int samples = CheckSearches();
        int splits = CheckChunking();
        CheckLimits();
        Console.WriteLine($"Checked {samples} byte sequences, {splits} stream splits and the line length limit.");
        return 0;
    }

    private static int CheckSearches()
    {
        int samples = 0;
        for (int length = 0; length <= 6; length++)
        {
            Visit(new byte[length], 0);
        }

        // Exhaust every one-byte edit of a well-formed request,
        // including edits to the name, separator and arguments.
        Mutate("read message"u8.ToArray());
        Mutate("apply_patch\tpending diff"u8.ToArray());
        try
        {
            Records.NextBytesChecked("read incomplete"u8);
            throw new InvalidOperationException("Accepted an incomplete request.");
        }
        catch (ArgumentException)
        {
            // Only the generated entry point rejects the missing terminator.
        }

        return samples;

        void Visit(byte[] data, int position)
        {
            if (position == data.Length)
            {
                Check(data);
                return;
            }

            ReadOnlySpan<byte> alphabet = [0, 9, 10, 13, 32, 120];
            foreach (byte value in alphabet)
            {
                data[position] = value;
                Visit(data, position + 1);
            }
        }

        void Mutate(byte[] line)
        {
            for (int i = 0; i < line.Length; i++)
            {
                byte original = line[i];
                for (int value = 0; value <= byte.MaxValue; value++)
                {
                    line[i] = (byte)value;
                    Check(line);
                }

                line[i] = original;
            }
        }

        void Check(ReadOnlySpan<byte> data)
        {
            samples++;
            int first = 0;
            int ready = 0;
            int split = -1;
            bool clean = !data.IsEmpty;
            for (int i = 0; i < data.Length; i++)
            {
                if (data[i] == 10)
                {
                    if (first == 0) first = i + 1;
                    ready = i + 1;
                }

                if (split < 0 && data[i] is 9 or 32) split = i;
                if (data[i] is 0 or 10 or 13) clean = false;
            }

            AuditEvent expected = AuditEvent.Reject;
            if (clean && split > 0 && split < data.Length - 1)
            {
                if (data[..split].SequenceEqual("read"u8)) expected = AuditEvent.Read;
                if (data[..split].SequenceEqual("apply_patch"u8)) expected = AuditEvent.Review;
            }

            if (Records.ReadyBytes(data) != ready || first != 0 && Records.NextBytesChecked(data) != first ||
                Records.Separator(data) != split || Records.SingleLine(data) != clean || Records.Classify(data) != expected)
            {
                throw new InvalidOperationException($"Search mismatch in generated sample {samples}.");
            }
        }
    }

    private static int CheckChunking()
    {
        // Include cuts inside a UTF-8 code point and immediately before
        // and after each terminator. The final request is still partial.
        ReadOnlySpan<byte> data = "read café notes\napply_patch\tpending diff\nread.more x\n\nread x\r\nread \0\nread end"u8;
        ReadOnlySpan<AuditEvent> expected =
            [AuditEvent.Read, AuditEvent.Review, AuditEvent.Reject, AuditEvent.Reject, AuditEvent.Reject, AuditEvent.Reject];
        var events = new List<AuditEvent>();
        var inbox = new Inbox(events.Add);
        int splits = 0;
        for (int i = 0; i <= data.Length; i++)
        {
            for (int j = i; j <= data.Length; j++)
            {
                events.Clear();
                inbox.Append(data[..i]);
                inbox.Append(data[i..j]);
                inbox.Append(data[j..]);
                if (!expected.SequenceEqual(events.ToArray()))
                {
                    throw new InvalidOperationException($"Unexpected audit events for splits {i} and {j}.");
                }

                inbox.Append("\n"u8);
                inbox.Complete();
                if (events.Count != expected.Length + 1 || events[^1] != AuditEvent.Read)
                {
                    throw new InvalidOperationException("Failed to retain the incomplete suffix.");
                }

                splits++;
            }
        }

        return splits;
    }

    private static void CheckLimits()
    {
        byte[] line = new byte[Inbox.MaxLineBytes];
        Array.Fill(line, (byte)'x');
        "read "u8.CopyTo(line);
        var events = new List<AuditEvent>();
        var inbox = new Inbox(events.Add);
        inbox.Append(line);
        inbox.Append("\n"u8);
        inbox.Append(line);
        inbox.Append("x"u8);
        inbox.Append("read suffix\nread ok\nread unfinished"u8);
        inbox.Complete();
        inbox.Complete();
        ReadOnlySpan<AuditEvent> expected = [AuditEvent.Read, AuditEvent.Reject, AuditEvent.Read, AuditEvent.Reject];
        if (!expected.SequenceEqual(events.ToArray()))
        {
            throw new InvalidOperationException("Oversize or partial request escaped rejection.");
        }
    }
}
