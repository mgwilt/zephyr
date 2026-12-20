using System;

namespace AgentInbox;

// The transport owns its byte buffers. Only the fixed event type
// crosses the audit boundary. One caller feeds this instance in order.
internal sealed class Inbox(Action<AuditEvent> publish)
{
    internal const int MaxLineBytes = 4096;

    private readonly byte[] _buffer = new byte[MaxLineBytes];
    private int _used;
    private bool _discard;

    public void Append(ReadOnlySpan<byte> chunk)
    {
        int ready = Records.ReadyBytes(chunk);
        ReadOnlySpan<byte> records = chunk[..ready];
        while (!records.IsEmpty)
        {
            int consumed = Records.NextBytesChecked(records);
            Buffer(records[..(consumed - 1)]);
            Emit(_discard ? AuditEvent.Reject : Records.Classify(_buffer.AsSpan(0, _used)));
            records = records[consumed..];
        }

        Buffer(chunk[ready..]);
    }

    public void Complete()
    {
        // A transport close cannot supply a missing terminator.
        if (_used != 0 || _discard)
        {
            Emit(AuditEvent.Reject);
        }
    }

    private void Buffer(ReadOnlySpan<byte> bytes)
    {
        if (_discard || bytes.Length > _buffer.Length - _used)
        {
            // Discard through the next newline. A suffix of an oversized
            // request must never be treated as a fresh command.
            _discard = true;
            return;
        }

        bytes.CopyTo(_buffer.AsSpan(_used));
        _used += bytes.Length;
    }

    private void Emit(AuditEvent item)
    {
        _buffer.AsSpan(0, _used).Clear();
        _used = 0;
        _discard = false;
        publish(item);
    }
}
