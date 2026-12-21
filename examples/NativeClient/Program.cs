using System;
using System.Runtime.InteropServices;
using static Zephyr.Generated.NativeMethods;
using AuditEvent = Zephyr.Generated.NativeEnums.AgentInbox_AuditEvent;
using CommandRoute = Zephyr.Generated.NativeEnums.AgentCommands_Route;
using Completion = Zephyr.Generated.NativeRecords.AgentTelemetry_Completion;
using Lease = Zephyr.Generated.NativeRecords.AgentLeases_Lease;
using Permission = Zephyr.Generated.NativeEnums.AgentDispatch_Permission;
using Phase = Zephyr.Generated.NativeEnums.AgentLeases_Phase;
using Route = Zephyr.Generated.NativeEnums.AgentFrames_Route;
using Tool = Zephyr.Generated.NativeEnums.AgentDispatch_Tool;
using Verdict = Zephyr.Generated.NativeEnums.AgentDispatch_Verdict;

namespace NativeClient;

internal static class Program
{
    public static void Main()
    {
        Architecture architecture = RuntimeInformation.ProcessArchitecture;
        if (!(OperatingSystem.IsMacOS() && architecture == Architecture.Arm64 ||
              OperatingSystem.IsLinux() && architecture is Architecture.Arm64 or Architecture.X64))
        {
            try
            {
                Native_Admission_Slot(42);
            }
            catch (PlatformNotSupportedException)
            {
                Console.WriteLine("Cross-compiled native client rejected this host before loading the library.");
                return;
            }

            throw new InvalidOperationException("Expected the generated platform guard.");
        }

        CheckReconnectedStream();
        CheckBatch();
        CheckInbox();
        CheckOutbox();
        CheckPlans();
        CheckTelemetry();

        Check(AgentCommands_Protocol_Classify("read"u8) == CommandRoute.Read);
        Check(AgentCommands_Protocol_Classify("read.more"u8) == CommandRoute.Reject);
        Check(AgentCommands_Protocol_Parse("call apply_patch\r\n"u8) == CommandRoute.Review);
        Check(AgentCommands_Protocol_Parse("call read\0\r\n"u8) == CommandRoute.Reject);
        Reject(() => AgentCommands_Protocol_Parse("call read\n"u8));
        Reject(() => AgentCommands_Protocol_Parse("CALL read\r\n"u8));
        Reject(() => AgentCommands_Protocol_Parse([]));
        Check(AgentCommands_Protocol_SameProposal("new"u8, "new"u8));
        Check(!AgentCommands_Protocol_SameProposal("new"u8, "new!"u8));

        Check(AgentFrames_Commands_Classify([1, 1, 7, 10]) == Route.Read);
        Check(AgentFrames_Commands_Classify([1, 2, 3, 7, 10, 8, 10]) == Route.Review);
        Check(AgentFrames_Commands_Classify([1, 2, 1, 7, 10, 8, 10]) == Route.Reject);
        Check(AgentFrames_Commands_Classify([]) == Route.Reject);

        Span<byte> frame = stackalloc byte[18];
        frame[16] = 42;
        frame[17] = 43;
        Check(AgentEnvelope_Patch_TrySeal(frame, ulong.MaxValue, 0xF0000001));
        Check(AgentEnvelope_Patch_Matches(frame, [42, 43], ulong.MaxValue, 0xF0000001));
        Check(!AgentEnvelope_Patch_Matches(frame, [42, 44], ulong.MaxValue, 0xF0000001));
        Check(!AgentEnvelope_Patch_Matches(frame, [42, 43], ulong.MaxValue, 0xF0000000));
        Check(!AgentEnvelope_Patch_TryAcknowledge(frame[..8], 42));
        Check(AgentEnvelope_Patch_TryAcknowledge(frame, 0x800000000000002A));
        Check(AgentEnvelope_Patch_Acknowledged(frame) == 0x800000000000002A);
        Check(AgentEnvelope_Patch_Acknowledged(frame[..8]) == 0);

        // A readonly record crosses the ABI as eight scalar arguments and
        // two result registers. Keep the high bits of both identity fields.
        var waiting = new Lease(0, uint.MaxValue - 2, ushort.MaxValue - 2, Phase.Waiting, false);
        var active = AgentLeases_Work_Claim(waiting, long.MinValue, waiting.Generation, true);
        var retry = AgentLeases_Work_Restart(active, long.MinValue, active.Generation, true);
        Check(retry == new Lease(long.MinValue, uint.MaxValue, ushort.MaxValue, Phase.Running, false));
        Check(AgentLeases_Work_Finish(retry, long.MinValue, active.Generation, true) == retry);
        var completed = AgentLeases_Work_Finish(retry, long.MinValue, retry.Generation, true);
        Check(completed == new Lease(0, uint.MaxValue, ushort.MaxValue, Phase.Completed, true));
        Check(!AgentLeases_Work_Retry(completed));
        Reject(() => AgentLeases_Work_Restart(active, long.MinValue, active.Generation, false));
        Reject(() => AgentLeases_Work_Retry(completed with { Charged = false }));

        Check(AgentAllowance_Budget_Grant(1_000, 950, 120) == 50);
        Check(AgentAllowance_Budget_Next([2, 9, 4], 1, 5) == 3);
        Reject(() => AgentAllowance_Budget_Grant(5, 7, 1));
        Reject(() => AgentAllowance_Budget_Next([2, 9, 4], 4, 1));

        // Enum wrappers are generated from the verified policy. The private
        // import uses short, byte and sbyte even for tuple and span fields.
        Permission grants = Permission.Read | Permission.Publish;
        Check(AgentDispatch_Dispatch_Known(grants));
        Check(!AgentDispatch_Dispatch_Known((Permission)255));
        Check(AgentDispatch_Dispatch_Decide((Tool)short.MinValue, grants) == Verdict.Deny);
        Check(AgentDispatch_Dispatch_Plan((Tool.Inspect, grants)) == (Verdict.Allow, true));
        Check(AgentDispatch_Dispatch_Plan((Tool.Publish, grants)) == (Verdict.Review, false));
        Check(AgentDispatch_Dispatch_Complete(Verdict.Review, true, 1, 2) == Verdict.Deny);
        Check(AgentDispatch_Dispatch_Ready([Verdict.Allow, Verdict.Allow]));
        Check(!AgentDispatch_Dispatch_Ready([Verdict.Allow, (Verdict)sbyte.MinValue]));
        Reject(() => AgentDispatch_Dispatch_Complete(Verdict.Deny, true, 1, 1));

        // A stale approval must never reach the unchecked NextRevision kernel.
        Check(AgentRules_Review_Preview(4, 4, true, true, false));
        Check(!AgentRules_Review_Preview(4, 5, true, true, false));
        Check(AgentRules_Review_NextRevision(4, 4, true, true, false) == 5);
        Reject(() => AgentRules_Review_NextRevision(4, 5, true, true, false));
        Reject(() => AgentRules_Review_NextRevision(4, 4, true, true, true));
        Reject(() => AgentRules_Review_NextRevision(int.MaxValue, int.MaxValue, true, true, false));

        Check(Native_Admission_Reserve(int.MaxValue, int.MaxValue - 3, 100) == 3);
        Check(Native_Admission_BatchCount(uint.MaxValue, 2) == 2147483648u);
        for (int attempt = 0; attempt <= byte.MaxValue; attempt++)
        {
            Check(Native_Admission_RetryDelayMs((byte)attempt) == (attempt >= 10 ? 60000 : 100 << attempt));
        }

        Reject(() => Native_Admission_BatchCount(42, 0));

        // The generated methods keep the original tuple names. The import
        // uses scalar arguments and a fixed-width C result structure.
        var pool = (Tokens: 100, Slots: 3);
        Check(AgentDecisions_Planner_Allowed(pool, (true, 25)));
        var reserved = AgentDecisions_Planner_Reserve(pool, (true, 25));
        Check(reserved.Run && reserved.Charge == 25 && reserved.Tokens == 75 && reserved.Slots == 2);
        Check(AgentDecisions_Planner_Reserve(pool, (false, 25)) == (false, 0, 100, 3));
        Check(AgentDecisions_Planner_Prefix(pool, [10, 25, 80, 5]) == (2, 35, 65));
        Check(AgentDecisions_Planner_Prefix(pool, []) == (0, 0, 100));
        Check(AgentDecisions_Planner_Settle((25, 75), 13) == (12, 87));
        Reject(() => AgentDecisions_Planner_Reserve((-1, 2), (true, 1)));
        Reject(() => AgentDecisions_Planner_Settle((25, 75), 26));
        var receipt = NativeTuples_Receipt_Stamp((0, '文', uint.MaxValue),
            (uint.MaxValue, uint.MaxValue), true, long.MinValue, false);
        Check(receipt == (true, 0, '文', uint.MaxValue, long.MinValue));
        Check(NativeTuples_Receipt_Stamp((sbyte.MinValue, 'λ', 0), (0, 0), true, long.MaxValue, false)
            == (false, sbyte.MinValue, 'λ', 0, long.MaxValue));
        Check(!NativeTuples_Receipt_Stamp((0, 'X', 1), (1, 1), true, 0, true).Accepted);

        Check(AgentAccounting_Charges_Tokens(uint.MaxValue, 2, 3, 4, 5, 6, 7, uint.MaxValue) == 2UL * uint.MaxValue + 27);
        Check(AgentAccounting_Charges_PerWorker(long.MinValue, 1) == long.MinValue);
        Check(ServiceKernels_Inventory_TryReserve(20, 5) == 15);
        Check(ServiceKernels_Inventory_TryReserve(20, int.MinValue) == 20);
        Check(ServiceKernels_Inventory_Debit(20, 20) == 0);
        Reject(() => ServiceKernels_Inventory_Debit(20, 21));
        Check(AgentAccounting_Charges_PerWorker(-9, 2) == -4);
        Reject(() => AgentAccounting_Charges_PerWorker(1, 0));
        Check(AgentAccounting_Charges_WindowStart(-9, 2) == -12);
        Check(AgentAccounting_Charges_WindowStart(-1, 63) == long.MinValue);
        Reject(() => AgentAccounting_Charges_WindowStart(1, 64));
        Check(AgentAccounting_Ledger_Usage([]) == 0);
        Check(AgentAccounting_Ledger_Usage([uint.MaxValue, 3, uint.MaxValue]) == 2L * uint.MaxValue + 3);
        Check(AgentAccounting_Ledger_Net([int.MinValue, 7, int.MaxValue]) == 6);
        Check(AgentAccounting_Ledger_Net([int.MinValue, int.MinValue]) == 2L * int.MinValue);
        Check(AgentProofs_Accounting_Balance(100, [75, 40, -20]) == 5);
        byte[] audit = [0, 0, 42];
        AgentProofs_Accounting_Record(audit, 7);
        Check(audit is [2, 7, 42]);
        Reject(() => AgentProofs_Accounting_Record(new byte[1], 7));

        Check(AgentPermissions_ToolBatch_Allows([2, 7, 3], [4, 5]));
        Check(!AgentPermissions_ToolBatch_Allows([2, 7, 3], [3, 6]));
        Check(AgentPermissions_ToolBatch_Allows([], [1]));
        Check(AgentPermissions_ToolBatch_Unique([0, 255, 1]));
        Check(!AgentPermissions_ToolBatch_Unique([7, 3, 7]));
        Check(AgentQuotas_RunBudget_RetrySlots([1, 2, 1, 1], 2) == 2);
        Check(AgentQuotas_RunBudget_RetrySlots([1, 2, 1, 1], 4) == 3);
        Check(AgentQuotas_RunBudget_RetrySlots([1], 0) == 0);
        Reject(() => AgentQuotas_RunBudget_RetrySlots([1], -1));

        Check(AgentEvents_Framing_SingleLine("""{"event":"ready"}"""u8));
        Check(!AgentEvents_Framing_SingleLine("job\nforged"u8));
        Check(!AgentEvents_Framing_SingleLine("job\r"u8));
        Check(!AgentEvents_Framing_SingleLine("job\0hidden"u8));
        Check(!AgentEvents_Framing_SingleLine([]));
        Check(AgentEvents_Framing_Completed("first\nsecond\npending"u8) == 2);
        Check(AgentEvents_Framing_Completed([]) == 0);
        byte[] invalid = "tool\nforged\0"u8.ToArray();
        Check(!AgentEvents_Normalization_TryFlatten(invalid));
        Check(invalid.AsSpan().SequenceEqual("tool\nforged\0"u8));
        byte[] eventText = "start\r\nfinish"u8.ToArray();
        Check(AgentEvents_Normalization_TryFlatten(eventText));
        Check(eventText.AsSpan().SequenceEqual("start  finish"u8));

        byte[] envelope = [0, 0, 42, 7, 8];
        Check(AgentHandoff_Envelope_Prepare(envelope) == 42);
        Check(envelope is [1, 42, 42, 7, 8]);
        AgentHandoff_Envelope_WriteHeader(envelope, 8);
        Check(envelope is [1, 8, 42, 7, 8]);
        Reject(() => AgentHandoff_Envelope_WriteHeader(new byte[1], 7));
        Reject(() => AgentHandoff_Envelope_Prepare(new byte[2]));
        Check(AgentHandoff_Envelope_Completed("old\nnew\nend\n"u8, 4, 7) == 1);
        Check(AgentHandoff_Envelope_Completed("job\n"u8, 4, 0) == 0);
        Reject(() => AgentHandoff_Envelope_Completed("job\n"u8, 1, int.MaxValue));

        // Spans stay managed at the call site. Only the generated binding pins them.
        byte[] transcript = "job\t42\nnext"u8.ToArray();
        int length = NativeBuffers_Scanner_FirstMarker(transcript, (byte)'\n');
        Check(length == 6);
        Check(NativeBuffers_Scanner_FirstMarker([], 0) == -1);
        Span<byte> record = stackalloc byte[length];
        Buffers_Copy_CopyPrefix(transcript.AsSpan(0, length), record);
        NativeBuffers_Transcript_Flatten(record);
        Check(record.SequenceEqual("job 42"u8));
        Reject(() => Buffers_Copy_CopyPrefix(transcript.AsSpan(0, 4), transcript.AsSpan(1, 4)));
        Reject(() => Buffers_Copy_CopyPrefix(transcript, new byte[1]));
        Check(transcript.AsSpan().SequenceEqual("job\t42\nnext"u8));

        // The compiled copy may use 64-byte groups, single vectors and a
        // short tail. Use distinct unaligned starts and retain both canaries.
        byte[] request = new byte[275];
        byte[] staging = new byte[277];
        for (int i = 0; i < request.Length; i++)
        {
            request[i] = unchecked((byte)(i * 17));
        }

        foreach (int used in new[] { 0, 1, 15, 16, 17, 63, 64, 65, 127, 128, 273 })
        {
            ReadOnlySpan<byte> batch = request.AsSpan(1, used);
            foreach (byte marker in new byte[] { 0, 10, 127, 128, 255 })
            {
                Check(NativeBuffers_Scanner_FirstMarker(batch, marker) == batch.IndexOf(marker));
            }

            staging.AsSpan().Fill(0xa5);
            Buffers_Copy_CopyPrefix(batch, staging.AsSpan(3));
            Check(staging.AsSpan(3, used).SequenceEqual(batch));
            Check(staging[2] == 0xa5 && staging[3 + used] == 0xa5);
        }

        Check(NativeBuffers_Records_ReadStatus([short.MinValue], 0) == short.MinValue);
        Reject(() => NativeBuffers_Records_ReadStatus([], 0));
        short[] history = [short.MinValue, -1, 0, -1, short.MaxValue];
        Check(NativeBuffers_Records_LatestStatus(history, -1, 0) == 3);
        Check(NativeBuffers_Records_LatestStatus(history, short.MinValue, short.MinValue) == 0);
        Check(NativeBuffers_Records_LatestStatus(history, short.MinValue, short.MaxValue) == 4);
        Reject(() => NativeBuffers_Records_LatestStatus([], 0, 1));
        Reject(() => NativeBuffers_Records_LatestStatus(history, 1, 2));
        Reject(() => NativeBuffers_Records_LatestStatus(history, 1, -1));
        var packed = new byte[3];
        Reject(() => NativeBuffers_Records_ReadStatus(MemoryMarshal.Cast<byte, short>(packed.AsSpan(1)), 0));
        ulong[] owners = [ulong.MaxValue, 1];
        Check(NativeBuffers_Records_ReplaceOwner(owners, 0, 42) == ulong.MaxValue);
        Check(owners is [42, 1]);
        ulong[] table = [ulong.MaxValue, 1, 2, 3];
        NativeBuffers_Records_MoveOwners(table, 0, 1, 3);
        Check(table is [ulong.MaxValue, ulong.MaxValue, 1, 2]);
        NativeBuffers_Records_MoveOwners(table, 1, 0, 3);
        Reject(() => NativeBuffers_Records_MoveOwners(table, 1, 0, int.MaxValue));
        Check(table is [ulong.MaxValue, 1, 2, 2]);

        char[] labels = ['a', 'λ'];
        Check(NativeClient_Channels_Update(labels, "route/文", '文') == 'a');
        Reject(() => NativeClient_Channels_Update(labels, "route/λ", 'x'));
        Reject(() => NativeClient_Channels_Update(labels, labels, 'λ'));
        Check(labels is ['文', 'λ']);
        Check(NativeClient_Channels_Advance(uint.MaxValue, 0) == 0);
        Reject(() => NativeClient_Channels_Advance(uint.MaxValue, 1));

        Console.WriteLine($"Managed client passed {architecture} policy, record, tuple, span and runtime guard checks.");
    }

    private static void Check(bool condition)
    {
        if (!condition)
        {
            throw new InvalidOperationException("The native kernel returned an unexpected result.");
        }
    }

    private static void CheckBatch()
    {
        int[] jobs = [int.MinValue, -2, -3, 4, 5, 6, 7, int.MaxValue];
        Check(Native_WorkQueue_Preview(jobs, 7, 0) == int.MaxValue);
        Check(Native_WorkQueue_Preview(jobs, 7, 7) == int.MinValue);
        Check(Native_WorkQueue_Preview(jobs, 7, 1) == -2);
        Reject(() => Native_WorkQueue_Preview(jobs, 8, 0));
        Reject(() => Native_WorkQueue_Preview(jobs, 0, -1));
        Reject(() => Native_WorkQueue_Preview(jobs.AsSpan(1), 0, 1));
        Check(jobs[0] == int.MinValue && jobs[^1] == int.MaxValue);

        byte[] queue = [4, 5, 6, 7, 8, 9];
        // 0x1B selects positions 3, 2, 1, 0. The first store would
        // destroy the third input if we read directly from the queue.
        Check(AgentBatch_Dispatch_TrySchedule(queue.AsSpan(0, 4), 0x1B, queue.AsSpan(1)));
        Check(queue.AsSpan().SequenceEqual(new byte[] { 4, 7, 6, 5, 4, 9 }));
        Check(AgentBatch_Dispatch_TrySchedule(queue.AsSpan(1, 4), 0x1B, queue.AsSpan(1)));
        Check(queue.AsSpan().SequenceEqual(new byte[] { 4, 4, 5, 6, 7, 9 }));
        Check(!AgentBatch_Dispatch_TrySchedule(queue.AsSpan(0, 4), 0xA4, queue));
        Reject(() => AgentBatch_Dispatch_TrySchedule(queue, 0xE4, queue));
        Reject(() => AgentBatch_Dispatch_TrySchedule(queue.AsSpan(0, 3), 0xE4, queue));
        Reject(() => AgentBatch_Dispatch_TrySchedule(queue.AsSpan(0, 4), 0xE4, queue.AsSpan(3)));
        Check(queue.AsSpan().SequenceEqual(new byte[] { 4, 4, 5, 6, 7, 9 }));
    }

    private static void CheckOutbox()
    {
        byte[] queue = [2, 5, 2, 103, 104];
        int used = AgentOutbox_Pending_Prepend(queue, 3, 5);
        Check(used == 4 && queue.AsSpan().SequenceEqual(new byte[] { 5, 2, 5, 2, 104 }));
        Check(AgentOutbox_Pending_Latest(queue.AsSpan(0, used), 5) == 2);
        Check(AgentOutbox_Pending_Latest(queue.AsSpan(0, used), 104) == -1);
        Reject(() => AgentOutbox_Pending_Prepend(queue, queue.Length, 0));
        Reject(() => AgentOutbox_Pending_Retire(queue, -1));
        Check(queue.AsSpan().SequenceEqual(new byte[] { 5, 2, 5, 2, 104 }));
        AgentOutbox_Pending_Retire(queue, 2);
        Check(queue.AsSpan().SequenceEqual(new byte[] { 5, 2, 0, 0, 0 }));
        Check(AgentOutbox_Pending_Latest([], 0) == -1);
        AgentOutbox_Pending_Retire([], 0);
        Reject(() => AgentOutbox_Pending_Prepend([], 0, 1));

        for (int worker = 0; worker <= byte.MaxValue; worker++)
        {
            byte[] one = new byte[1];
            Check(AgentOutbox_Pending_Prepend(one, 0, (byte)worker) == 1);
            Check(AgentOutbox_Pending_Latest(one, (byte)worker) == 0);
            AgentOutbox_Pending_Retire(one, 0);
            Check(one[0] == 0);
        }
    }

    private static void CheckPlans()
    {
        Check(AgentPlan_ApprovalBatch_Valid([]));
        Check(!AgentPlan_ApprovalBatch_CanRun([], 0));
        Check(!AgentPlan_ApprovalBatch_CanRun([1, 2], -1));
        Check(!AgentPlan_ApprovalBatch_CanRun([1, 2], 2));
        Reject(() => AgentPlan_ApprovalBatch_Approved([], 0));
        Reject(() => AgentPlan_ApprovalBatch_Approved([1, 2], 2));
        for (int code = 0; code <= byte.MaxValue; code++)
        {
            byte[] plan = [1, (byte)code];
            bool valid = code is 1 or 2;
            Check(AgentPlan_ApprovalBatch_Valid(plan) == valid);
            Check(AgentPlan_ApprovalBatch_CanRun(plan, 0) == valid);
            Check(AgentPlan_ApprovalBatch_CanRun(plan, 1) == (code == 1));
            if (valid)
            {
                Check(AgentPlan_ApprovalBatch_Approved(plan, 1) == (code == 1));
            }
            else
            {
                Reject(() => AgentPlan_ApprovalBatch_Approved(plan, 0));
            }
        }
    }

    private static void CheckTelemetry()
    {
        var read = new Completion(long.MinValue, 1024, 1, true, true);
        var sample = AgentTelemetry_Dashboard_Project(read);
        Check(sample is { Category: 1, SizeBand: 2, Succeeded: true, Color: > 0 and <= 7 });
        Check(sample.Category == AgentTelemetry_Dashboard_Category(read));
        Check(sample.SizeBand == AgentTelemetry_Dashboard_Band(read));
        Check(sample == AgentTelemetry_Dashboard_Project(read with { RequestId = 42, Bytes = 8191 }));
        Check(sample.Color == AgentTelemetry_Dashboard_Accent(read with { Bytes = uint.MaxValue, Succeeded = false }));
        Check(AgentTelemetry_Dashboard_Project(read with { Allowed = false }) == default);
        Check(AgentTelemetry_Dashboard_Project(read with { Tool = 99 }) ==
            AgentTelemetry_Dashboard_Project(read with { Tool = 255 }));
    }

    private static void CheckInbox()
    {
        ReadOnlySpan<byte> batch = "read x\napply_patch\ty\nread incomplete"u8;
        int ready = AgentInbox_Records_ReadyBytes(batch);
        ReadOnlySpan<byte> records = batch[..ready];
        Check(batch[ready..].SequenceEqual("read incomplete"u8));
        int first = AgentInbox_Records_NextBytes(records);
        Check(first == 7);
        Check(AgentInbox_Records_Classify(records[..(first - 1)]) == AuditEvent.Read);
        Check(AgentInbox_Records_Classify(records[first..^1]) == AuditEvent.Review);
        Check(AgentInbox_Records_Classify("read x\0y"u8) == AuditEvent.Reject);
        Check(AgentInbox_Records_Separator("read\tx y"u8) == 4);
        Check(AgentInbox_Records_Separator([]) == -1);
        Check(!AgentInbox_Records_SingleLine("read x\r"u8));
        Check(AgentInbox_Records_SingleLine("read x"u8));
        Check(AgentInbox_Records_ReadyBytes([]) == 0);
        Reject(() => AgentInbox_Records_NextBytes("read x"u8));
        Reject(() => AgentInbox_Records_NextBytes([]));
    }

    private static void CheckReconnectedStream()
    {
        // The remote receipts confirm the first two messages. Remove
        // only their bytes and stage the last message for review.
        ReadOnlySpan<ulong> expected = [10, 11, 12];
        ReadOnlySpan<ulong> recorded = [10, 11];
        Check(!AgentReplay_ReceiptLog_OutOfOrder(recorded));
        Check(AgentReplay_ReceiptLog_OutOfOrder([10, 11, 11]));
        Check(AgentReplay_ReceiptLog_Agreed(expected, recorded) == recorded.Length);
        Check(AgentReplay_ReceiptLog_First(recorded, 12) == -1);

        byte[] buffer = "okoktoken:ABC"u8.ToArray();
        int pending = AgentStream_ToolOutput_Consume(buffer, 4);
        Check(pending == 9 && buffer.AsSpan().SequenceEqual("token:ABC\0\0\0\0"u8));
        AgentStream_ToolOutput_Mask(buffer.AsSpan(0, pending), 6, 9);
        AgentStream_ToolOutput_ReserveHeader(buffer, 2);
        Check(buffer.AsSpan().SequenceEqual("\0\0token:***\0\0"u8));
        Check(AgentStream_ToolOutput_TryAppend(buffer, pending + 2, "end"u8) == -1);
        Check(buffer.AsSpan().SequenceEqual("\0\0token:***\0\0"u8));
        Check(AgentStream_ToolOutput_TryAppend(buffer, pending + 2, "\r\n"u8) == buffer.Length);
        Check(buffer.AsSpan().SequenceEqual("\0\0token:***\r\n"u8));

        byte[] audit = "12:.......!"u8.ToArray();
        Check(AgentStream_ToolOutput_AppendReview(audit.AsSpan(0, 9), 3) == -1);
        Check(audit.AsSpan().SequenceEqual("12:.......!"u8));
        Check(AgentStream_ToolOutput_AppendReview(audit.AsSpan(0, 10), 3) == 10);
        Check(audit.AsSpan().SequenceEqual("12:REVIEW\n!"u8));
        Reject(() => AgentStream_ToolOutput_AppendReview(audit, 12));

        // Chunk aliases the destination. The append must use the original
        // bytes even though the output begins inside the chunk.
        Check(AgentStream_ToolOutput_TryAppend(buffer, 3, buffer.AsSpan(2, 5)) == 8);
        Check(buffer.AsSpan(3, 5).SequenceEqual("token"u8));
        byte[] before = [.. buffer];
        Reject(() => AgentStream_ToolOutput_Consume(buffer, -1));
        Reject(() => AgentStream_ToolOutput_ReserveHeader(buffer, buffer.Length + 1));
        Reject(() => AgentStream_ToolOutput_Mask(buffer, 2, 1));
        Reject(() => AgentStream_ToolOutput_TryAppend(buffer, -1, buffer));
        Check(buffer.AsSpan().SequenceEqual(before));
    }

    private static void Reject(Action proposal)
    {
        try
        {
            proposal();
        }
        catch (ArgumentException)
        {
            return;
        }

        throw new InvalidOperationException("The generated guard accepted an invalid proposal.");
    }
}
