using System;
using System.Text;
using AgentContext;

// The host owns message boundaries. This example stores complete UTF-8 lines.
var window = new byte[100];
int used = ContextWindow.TryAppendChecked(window, 0, "system: preserve review rules\n"u8);
int removeAt = used;
used = ContextWindow.TryAppendChecked(window, used, "tool: obsolete\n"u8);
int removeCount = used - removeAt;
used = ContextWindow.TryAppendChecked(window, used, "review: approved revision 7\n"u8);
used = ContextWindow.DropChecked(window, used, removeAt, removeCount);
if (!window.AsSpan(..used).SequenceEqual("system: preserve review rules\nreview: approved revision 7\n"u8))
{
    throw new InvalidOperationException("Dropping the tool output changed the review.");
}

Console.Write(Encoding.UTF8.GetString(window, 0, used));

// Check every legal removal and every overlapping or short append in a
// small window against an independent copy of the original storage.
int drops = 0;
int appends = 0;
for (int capacity = 0; capacity <= 16; capacity++)
{
    var original = new byte[capacity];
    for (int i = 0; i < original.Length; i++)
    {
        original[i] = (byte)(i + 1);
    }

    for (int length = 0; length <= capacity; length++)
    {
        for (int start = 0; start <= capacity; start++)
        {
            for (int count = 0; count <= capacity - start; count++)
            {
                if (start + count <= length)
                {
                    byte[] copy = (byte[])original.Clone();
                    int next = ContextWindow.DropChecked(copy, length, start, count);
                    if (next != length - count)
                    {
                        throw new InvalidOperationException("Drop returned the wrong length.");
                    }

                    for (int i = 0; i < copy.Length; i++)
                    {
                        byte expected = i < start || i >= length ? original[i] :
                            i < next ? original[i + count] : (byte)0;
                        if (copy[i] != expected)
                        {
                            throw new InvalidOperationException($"Drop changed byte {i} incorrectly.");
                        }
                    }

                    drops++;
                }

                byte[] buffer = (byte[])original.Clone();
                int result = ContextWindow.TryAppendChecked(buffer, length, buffer.AsSpan(start, count));
                int end = count <= capacity - length ? length + count : -1;
                if (result != end)
                {
                    throw new InvalidOperationException("TryAppend returned the wrong length.");
                }

                for (int i = 0; i < buffer.Length; i++)
                {
                    byte expected = i >= length && i < end ? original[start + (i - length)] : original[i];
                    if (buffer[i] != expected)
                    {
                        throw new InvalidOperationException($"TryAppend changed byte {i} incorrectly.");
                    }
                }

                appends++;
            }
        }
    }
}

byte[] sentinels = [1, 2, 3];
Reject(() => ContextWindow.DropChecked(null!, 0, 0, 0));
Reject(() => ContextWindow.DropChecked(sentinels, 4, 0, 0));
Reject(() => ContextWindow.DropChecked(sentinels, 3, 1, int.MaxValue));
Reject(() => ContextWindow.DropChecked(sentinels, 3, -1, 1));
Reject(() => ContextWindow.TryAppendChecked(sentinels, -1, "a"u8));
if (sentinels is not [1, 2, 3])
{
    throw new InvalidOperationException("A rejected request mutated the window.");
}

Console.WriteLine($"Checked {drops} removals, {appends} appends and five invalid context updates.");

static void Reject(Action request)
{
    try
    {
        request();
        throw new InvalidOperationException("An invalid context update reached the kernel.");
    }
    catch (ArgumentException)
    {
        // Expected rejection at the generated public boundary.
    }
}
