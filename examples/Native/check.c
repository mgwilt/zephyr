// Differential tests for the generated C ABI. No Zephyr or .NET runtime is linked.
#if defined(__linux__)
#define _DEFAULT_SOURCE
#elif defined(__APPLE__)
#define _DARWIN_C_SOURCE
#endif
#include "policy.h"
#include <assert.h>
#include <limits.h>
#include <stddef.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <unistd.h>

static uint32_t next(uint32_t *state)
{
    *state = *state * 1664525u + 1013904223u;
    return *state;
}

static void check_copy_boundaries(void)
{
    // Exercise each combination of source and destination alignment around
    // one vector, one unrolled group and several groups with a scalar tail.
    uint8_t source[320], actual[320], expected[320];
    for (unsigned int i = 0; i < sizeof source; i++)
    {
        source[i] = (uint8_t)(31 * i + 3);
    }
    zephyr_Buffers_Copy_CopyPrefix(NULL, 0, NULL, 0);
    for (int input = 0; input < 16; input++)
    {
        for (int output = 1; output <= 16; output++)
        {
            for (int32_t length = 0; length <= 273; length++)
            {
                memset(actual, 0xa5, sizeof actual);
                memset(expected, 0xa5, sizeof expected);
                memcpy(expected + output, source + input, (size_t)length);
                zephyr_Buffers_Copy_CopyPrefix(source + input, length, actual + output, length + 1);
                assert(memcmp(actual, expected, sizeof actual) == 0);
                memset(expected + output, '*', (size_t)length);
                assert(zephyr_AgentBufferReview_Transcript_Mask(actual + output, length + 1, length) == length);
                assert(memcmp(actual, expected, sizeof actual) == 0);
                memset(expected + output, 0, (size_t)length);
                zephyr_Buffers_Redaction_Clear(actual + output, length + 1, length);
                assert(memcmp(actual, expected, sizeof actual) == 0);
            }
        }
    }
}

static void check_reductions(void)
{
    uint32_t charges[277], seed = 731;
    int32_t adjustments[277];
    uint8_t events[289];
    for (int variant = 0; variant < 4; variant++)
    {
        for (int i = 0; i < 277; i++)
        {
            uint32_t bits = next(&seed);
            charges[i] = variant == 0 ? UINT32_MAX : bits;
            adjustments[i] = variant == 0 ? INT32_MIN : variant == 1 ? INT32_MAX :
                variant == 2 ? (i % 2 == 0 ? INT32_MIN : INT32_MAX) : (int32_t)bits;
        }

        for (int i = 0; i < 289; i++)
        {
            events[i] = variant == 0 ? '\n' : variant == 1 ? 0 :
                variant == 2 ? (i % 3 == 0 ? '\n' : 'a') : (uint8_t)next(&seed);
        }

        // All input lengths through several blocks, each valid alignment,
        // with extreme high-bit values and dense as well as sparse matches.
        for (int start = 0; start < 16; start++)
        {
            int64_t used = 0, net = 0;
            int32_t lines = 0;
            for (int32_t length = 0; length <= 273; length++)
            {
                if (length > 0)
                {
                    used += charges[start % 4 + length - 1];
                    net += adjustments[start % 4 + length - 1];
                    lines += events[start + length - 1] == '\n';
                }

                assert(zephyr_AgentAccounting_Ledger_Usage(charges + start % 4, length) == used);
                assert(zephyr_AgentAccounting_Ledger_Net(adjustments + start % 4, length) == net);
                assert(zephyr_AgentEvents_Framing_Completed(events + start, length) == lines);
            }
        }
    }
}

static void check_search(void)
{
    uint8_t data[304];
    for (int offset = 0; offset < 16; offset++)
    {
        // Put the first match in each possible lane of an early, middle
        // or final block. A later duplicate must never hide it.
        for (int32_t position = 0; position < 273; position++)
        {
            uint8_t marker = (uint8_t)position;
            uint8_t *input = data + offset;
            memset(data, marker ^ 255, sizeof data);
            input[position] = input[position + 1] = marker;
            assert(zephyr_NativeBuffers_Scanner_FirstMarker(input, position, marker) == -1);
            assert(zephyr_NativeBuffers_Scanner_FirstMarker(input, position + 1, marker) == position);
            assert(zephyr_NativeBuffers_Scanner_FirstMarker(input, 274, marker) == position);
        }
    }
}

static void check_allowance(void)
{
    assert(!zephyr_AgentAllowance_Budget_Tokens(-1));
    assert(!zephyr_AgentAllowance_Budget_Tokens(1000001));
    assert(zephyr_AgentAllowance_Budget_Tokens(1000000));
    assert(zephyr_AgentAllowance_Budget_Grant(1000, 950, 120) == 50);
    assert(zephyr_AgentAllowance_Budget_Remaining(1000000, 1000000) == 0);
    assert(!zephyr_AgentAllowance_Budget_Window(1, INT32_MAX, INT32_MAX));
    assert(zephyr_AgentAllowance_Budget_Next(NULL, 0, 0, 1) == 0);

    uint8_t queue[32] = { 0 };
    for (int32_t length = 0; length <= 32; length++)
    {
        for (int32_t offset = 0; offset <= length; offset++)
        {
            assert(zephyr_AgentAllowance_Budget_Within(offset, length));
            for (int32_t slots = 0; slots <= 33; slots++)
            {
                int32_t count = zephyr_AgentAllowance_Budget_Take(queue, length, offset, slots);
                assert(count == (slots < length - offset ? slots : length - offset));
                assert(zephyr_AgentAllowance_Budget_Window(count, offset, length));
                assert(zephyr_AgentAllowance_Budget_Next(queue, length, offset, slots) == offset + count);
            }
        }
    }
}

static void check_telemetry(void)
{
    const int64_t ids[] = { INT64_MIN, -1, 0, 1, 42, INT64_MAX };
    const uint32_t sizes[] = { 0, 1, 1023, 1024, 1025, 8191, 8192, 8193, UINT32_MAX };
    uint8_t colors[4] = { 0 };
    for (int tool = 0; tool <= UINT8_MAX; tool++)
    {
        for (unsigned flags = 0; flags < 4; flags++)
        {
            bool allowed = (flags & 1) != 0, succeeded = (flags & 2) != 0;
            uint8_t category = !allowed ? 0 : tool == 1 || tool == 2 ? (uint8_t)tool : 3;
            for (size_t i = 0; i < sizeof ids / sizeof ids[0]; i++)
            {
                for (size_t j = 0; j < sizeof sizes / sizeof sizes[0]; j++)
                {
                    uint32_t bytes = sizes[j];
                    uint8_t band = !allowed ? 0 : bytes < 1024 ? 1 : bytes < 8192 ? 2 : 3;
                    struct zephyr_AgentTelemetry_Dashboard_Project_result sample =
                        zephyr_AgentTelemetry_Dashboard_Project(ids[i], bytes, (uint8_t)tool, allowed, succeeded);
                    assert(zephyr_AgentTelemetry_Dashboard_Category(ids[i], bytes, (uint8_t)tool, allowed, succeeded) == category);
                    assert(zephyr_AgentTelemetry_Dashboard_Band(ids[i], bytes, (uint8_t)tool, allowed, succeeded) == band);
                    assert(zephyr_AgentTelemetry_Dashboard_Accent(ids[i], bytes, (uint8_t)tool, allowed, succeeded) == sample.item4);
                    assert(sample.item1 == category && sample.item2 == band && sample.item3 == (allowed && succeeded));
                    assert(sample.item4 <= 7 && (sample.item4 == 0) == !allowed);
                    assert(colors[category] == 0 || colors[category] == sample.item4);
                    colors[category] = sample.item4;
                }
            }
        }
    }
}

static void check_leases(void)
{
    // Validate the field order at the C boundary independently of the
    // managed client's private P/Invoke return structure.
    _Static_assert(sizeof(struct zephyr_AgentLeases_Work_Restart_result) == 16, "Unexpected lease layout");
    _Static_assert(offsetof(struct zephyr_AgentLeases_Work_Claim_result, item5) == 15, "Unexpected charge offset");
    assert(!zephyr_AgentLeases_Work_Valid(0, 0, 0, 255, false));
    assert(!zephyr_AgentLeases_Work_Valid(0, 0, 0, 0, true));
    assert(!zephyr_AgentLeases_Work_CanClaim(0, 4, 1, 0, false, 5, 3, true));
    assert(!zephyr_AgentLeases_Work_CanClaim(0, 4, 1, 0, false, 5, 4, false));
    assert(!zephyr_AgentLeases_Work_CanClaim(0, UINT32_MAX, 1, 0, false, 5, UINT32_MAX, true));
    assert(!zephyr_AgentLeases_Work_CanClaim(0, 4, UINT16_MAX, 0, false, 5, 4, true));
    const int64_t workers[] = { INT64_MIN, -1, 1, INT64_MAX };
    const uint32_t generations[] = { 0, 42, UINT32_MAX - 2 };
    const uint16_t counts[] = { 0, 3, UINT16_MAX - 2 };
    for (size_t i = 0; i < sizeof workers / sizeof workers[0]; i++)
    {
        for (size_t j = 0; j < sizeof generations / sizeof generations[0]; j++)
        {
            for (size_t k = 0; k < sizeof counts / sizeof counts[0]; k++)
            {
                int64_t w = workers[i];
                uint32_t gen = generations[j];
                uint16_t n = counts[k];
                assert(zephyr_AgentLeases_Work_Valid(0, gen, n, 0, false));
                assert(zephyr_AgentLeases_Work_Retry(0, gen, n, 0, false) == (n != 0));
                assert(zephyr_AgentLeases_Work_CanClaim(0, gen, n, 0, false, w, gen, true));
                struct zephyr_AgentLeases_Work_Claim_result a =
                    zephyr_AgentLeases_Work_Claim(0, gen, n, 0, false, w, gen, true);
                assert(a.item1 == w && a.item2 == gen + 1 && a.item3 == n + 1 && a.item4 == 1 && !a.item5);
                assert(zephyr_AgentLeases_Work_Owns(w, gen + 1, n + 1, 1, false, w, gen + 1));
                struct zephyr_AgentLeases_Work_Restart_result b =
                    zephyr_AgentLeases_Work_Restart(a.item1, a.item2, a.item3, a.item4, a.item5, w, gen + 1, true);
                assert(b.item1 == w && b.item2 == gen + 2 && b.item3 == n + 2 && b.item4 == 1 && !b.item5);
                assert(!zephyr_AgentLeases_Work_Owns(w, gen + 2, n + 2, 1, false, w, gen + 1));
                struct zephyr_AgentLeases_Work_Finish_result late =
                    zephyr_AgentLeases_Work_Finish(b.item1, b.item2, b.item3, b.item4, b.item5, w, gen + 1, true);
                assert(late.item1 == w && late.item2 == gen + 2 && late.item3 == n + 2 && late.item4 == 1 && !late.item5);
                struct zephyr_AgentLeases_Work_Finish_result done =
                    zephyr_AgentLeases_Work_Finish(b.item1, b.item2, b.item3, b.item4, b.item5, w, gen + 2, true);
                assert(done.item1 == 0 && done.item2 == gen + 2 && done.item3 == n + 2 && done.item4 == 2 && done.item5);
            }
        }
    }
}

static void check_dispatch(void)
{
    // Exercise the direct table lookup and the inlined copy in Plan for
    // every bit pattern of the signed tool id and permission byte.
    for (int id = INT16_MIN; id <= INT16_MAX; id++)
    {
        int16_t tool = (int16_t)id;
        for (int bits = 0; bits <= UINT8_MAX; bits++)
        {
            int8_t expected = -1;
            if (bits <= 7)
            {
                if ((tool == 1 && (bits & 1)) || (tool == 2 && (bits & 2))) expected = 1;
                if (tool == 3 && (bits & 4)) expected = 2;
            }
            uint8_t grants = (uint8_t)bits;
            assert(zephyr_AgentDispatch_Dispatch_Known(grants) == (bits <= 7));
            assert(zephyr_AgentDispatch_Dispatch_Decide(tool, grants) == expected);
            struct zephyr_AgentDispatch_Dispatch_Plan_result plan =
                zephyr_AgentDispatch_Dispatch_Plan(tool, grants);
            assert(plan.item1 == expected && plan.item2 == (expected == 1));
        }
    }

    assert(zephyr_AgentDispatch_Dispatch_Complete(2, true, UINT32_MAX, UINT32_MAX) == 1);
    assert(zephyr_AgentDispatch_Dispatch_Complete(2, true, UINT32_MAX, 0) == -1);
    assert(zephyr_AgentDispatch_Dispatch_Complete(2, false, 0, 0) == -1);
    assert(!zephyr_AgentDispatch_Dispatch_Ready(NULL, 0));
    for (int status = INT8_MIN; status <= INT8_MAX; status++)
    {
        int8_t batch[] = { 1, (int8_t)status, 1 };
        assert(zephyr_AgentDispatch_Dispatch_Ready(batch, 3) == (status == 1));
    }
}

static void check_envelope(uint32_t x, uint32_t y, uint32_t revision)
{
    // Use an independent byte-by-byte layout, arbitrary alignment and
    // canaries around the header, payload and receipt.
    uint8_t storage[320], expected[320], body[273];
    uint64_t request = (uint64_t)x << 32 | y;
    int32_t count = (int32_t)(revision % sizeof body) + 1;
    int32_t length = 16 + count;
    size_t start = 1 + (y & 15);
    uint8_t *frame = storage + start;
    uint8_t *header = expected + start;
    memset(storage, 0xa5, sizeof storage);
    for (int i = 0; i < count; i++)
    {
        body[i] = (uint8_t)(revision + (uint32_t)i);
        frame[16 + i] = body[i];
    }
    memcpy(expected, storage, sizeof storage);
    if (request != 0)
    {
        header[0] = 1;
        header[1] = (uint8_t)(count >> 8);
        header[2] = (uint8_t)count;
        for (unsigned i = 0; i < 4; i++)
        {
            header[3 + i] = (uint8_t)(revision >> (8 * i));
        }
        for (unsigned i = 0; i < 8; i++)
        {
            header[7 + i] = (uint8_t)(request >> (56 - 8 * i));
        }
        header[15] = 2;
    }
    assert(zephyr_AgentEnvelope_Patch_TrySeal(frame, length, request, revision) == (request != 0));
    assert(memcmp(storage, expected, sizeof storage) == 0);
    assert(zephyr_AgentEnvelope_Patch_Matches(frame, length, body, count, request, revision) == (request != 0));
    assert(!zephyr_AgentEnvelope_Patch_Matches(frame, length, body, count, request, revision ^ 1));
    frame[16 + x % (uint32_t)count] ^= 1;
    assert(!zephyr_AgentEnvelope_Patch_Matches(frame, length, body, count, request, revision));
    memset(storage, 0xa5, sizeof storage);
    memset(expected, 0xa5, sizeof expected);
    int32_t size = (int32_t)(x & 15);
    bool fits = request != 0 && size >= 9;
    if (fits)
    {
        header[0] = 1;
        for (unsigned i = 0; i < 8; i++)
        {
            header[1 + i] = (uint8_t)(request >> (56 - 8 * i));
        }
    }
    assert(zephyr_AgentEnvelope_Patch_TryAcknowledge(frame, size, request) == fits);
    assert(memcmp(storage, expected, sizeof storage) == 0);
    assert(zephyr_AgentEnvelope_Patch_Acknowledged(frame, size) == (fits ? request : 0));
}

static void check_stream(void)
{
    // Compare the whole backing store, including guard bytes before
    // and after the active window. Vary source and destination offsets
    // independently so an in-place append can overlap in either direction.
    uint8_t actual[36], expected[36], original[36];
    for (unsigned i = 0; i < sizeof original; i++) original[i] = (uint8_t)(i * 73 + 1);
    assert(zephyr_AgentStream_ToolOutput_Consume(NULL, 0, 0) == 0);
    assert(zephyr_AgentStream_ToolOutput_TryAppend(NULL, 0, 0, NULL, 0) == 0);
    assert(zephyr_AgentStream_ToolOutput_AppendReview(NULL, 0, 0) == -1);
    zephyr_AgentStream_ToolOutput_ReserveHeader(NULL, 0, 0);
    zephyr_AgentStream_ToolOutput_Mask(NULL, 0, 0, 0);

    for (int32_t n = 0; n <= 32; n++)
    {
        uint8_t *window = actual + 2;
        for (int32_t k = 0; k <= n; k++)
        {
            memcpy(actual, original, sizeof actual);
            memcpy(expected, original, sizeof expected);
            memmove(expected + 2, expected + 2 + k, (size_t)(n - k));
            memset(expected + 2 + n - k, 0, (size_t)k);
            assert(zephyr_AgentStream_ToolOutput_Consume(window, n, k) == n - k);
            assert(memcmp(actual, expected, sizeof actual) == 0);

            memcpy(actual, original, sizeof actual);
            memcpy(expected, original, sizeof expected);
            memmove(expected + 2 + k, expected + 2, (size_t)(n - k));
            memset(expected + 2, 0, (size_t)k);
            zephyr_AgentStream_ToolOutput_ReserveHeader(window, n, k);
            assert(memcmp(actual, expected, sizeof actual) == 0);

            memcpy(actual, original, sizeof actual);
            memcpy(expected, original, sizeof expected);
            if (n - k >= 7) memcpy(expected + 2 + k, "REVIEW\n", 7);
            assert(zephyr_AgentStream_ToolOutput_AppendReview(window, n, k) == (n - k >= 7 ? k + 7 : -1));
            assert(memcmp(actual, expected, sizeof actual) == 0);

            for (int32_t end = k; end <= n; end++)
            {
                memcpy(actual, original, sizeof actual);
                memcpy(expected, original, sizeof expected);
                memset(expected + 2 + k, '*', (size_t)(end - k));
                zephyr_AgentStream_ToolOutput_Mask(window, n, k, end);
                assert(memcmp(actual, expected, sizeof actual) == 0);
            }

            for (int32_t from = 0; from <= n; from++)
            {
                for (int32_t count = 0; count <= n - from; count++)
                {
                    memcpy(actual, original, sizeof actual);
                    memcpy(expected, original, sizeof expected);
                    bool fits = count <= n - k;
                    if (fits) memmove(expected + 2 + k, expected + 2 + from, (size_t)count);
                    int32_t used = zephyr_AgentStream_ToolOutput_TryAppend(window, n, k, window + from, count);
                    assert(used == (fits ? k + count : -1));
                    assert(memcmp(actual, expected, sizeof actual) == 0);
                }
            }
        }
    }
}

static void check_owner_moves(uint8_t *page, size_t size)
{
    const uint64_t original[] = { 0, 1, UINT32_MAX, UINT64_C(1) << 32, UINT64_C(1) << 63, UINT64_MAX };
    const int32_t length = (int32_t)(sizeof original / sizeof *original);
    uint64_t expected[sizeof original / sizeof *original];
    zephyr_NativeBuffers_Records_MoveOwners(NULL, 0, 0, 0, 0);
    // Test the table against both the lower and the upper guard page.
    uint64_t *windows[] = { (uint64_t *)page, (uint64_t *)(page + size - sizeof original) };
    for (int32_t count = 0; count <= length; count++)
    {
        for (int32_t from = 0; from <= length - count; from++)
        {
            for (int32_t to = 0; to <= length - count; to++)
            {
                memcpy(expected, original, sizeof original);
                memmove(expected + to, expected + from, (size_t)count * sizeof *expected);
                for (size_t i = 0; i < sizeof windows / sizeof *windows; i++)
                {
                    memcpy(windows[i], original, sizeof original);
                    zephyr_NativeBuffers_Records_MoveOwners(windows[i], length, from, to, count);
                    assert(memcmp(windows[i], expected, sizeof expected) == 0);
                }
            }
        }
    }
}

static void check_tool_names(uint8_t *end)
{
    // Exact matches end immediately before the guard page. The C caller
    // supplies a valid envelope to Parse even for an unknown command.
    assert(zephyr_AgentCommands_Protocol_Classify(NULL, 0) == 0);
    assert(!zephyr_AgentCommands_Protocol_SameProposal(NULL, 0, NULL, 0));
    const char *names[] = {"read", "apply_patch"};
    for (int32_t which = 0; which < 2; which++)
    {
        size_t size = strlen(names[which]);
        assert(size <= INT32_MAX - 8);
        for (size_t n = 0; n <= size + 1; n++)
        {
            uint8_t *name = end - n;
            if (n > 0) memcpy(name, names[which], n);
            int32_t route = n == size ? which + 1 : 0;
            assert(zephyr_AgentCommands_Protocol_Classify(name, (int32_t)n) == route);
            uint8_t *line = end - n - 7;
            memcpy(line, "call ", 5);
            memcpy(line + 5, names[which], n);
            memcpy(end - 2, "\r\n", 2);
            assert(zephyr_AgentCommands_Protocol_Parse(line, (int32_t)n + 7) == route);
        }

        uint8_t *name = end - size;
        memcpy(name, names[which], size);
        for (size_t i = 0; i < size; i++)
        {
            uint8_t original = name[i];
            for (int value = 0; value <= UINT8_MAX; value++)
            {
                name[i] = (uint8_t)value;
                int32_t expected = value == original ? which + 1 : 0;
                assert(zephyr_AgentCommands_Protocol_Classify(name, (int32_t)size) == expected);
            }
            name[i] = original;
        }
    }
}

static void check_commands(uint8_t *end)
{
    // The byte after the message is inaccessible. In particular, a match
    // must not inspect a suffix before establishing the minimum length.
    assert(zephyr_AgentFrames_Commands_Classify(NULL, 0) == 0);
    for (int32_t n = 0; n <= 260; n++)
    {
        uint8_t *data = end - n;
        if (n > 0) memset(data, 1, (size_t)n);
        if (n < 4)
        {
            assert(zephyr_AgentFrames_Commands_Classify(data, n) == 0);
            continue;
        }

        data[n - 1] = 10;
        assert(zephyr_AgentFrames_Commands_Classify(data, n) == (n == 4));
        data[1] = 2;
        for (int count = 0; count <= UINT8_MAX; count++)
        {
            data[2] = (uint8_t)count;
            int expected = count > 0 && n == count + 4 ? 2 : 0;
            assert(zephyr_AgentFrames_Commands_Classify(data, n) == expected);
        }
    }
}

static void check_inbox_line(const uint8_t *data, int32_t n)
{
    int32_t first = 0, ready = 0, split = -1;
    bool clean = n > 0;
    for (int32_t i = 0; i < n; i++)
    {
        if (data[i] == '\n')
        {
            if (first == 0) first = i + 1;
            ready = i + 1;
        }
        if (split < 0 && (data[i] == ' ' || data[i] == '\t')) split = i;
        if (data[i] == 0 || data[i] == '\n' || data[i] == '\r') clean = false;
    }
    assert(zephyr_AgentInbox_Records_ReadyBytes(data, n) == ready);
    // The C export relies on the caller to establish this precondition.
    if (first != 0) assert(zephyr_AgentInbox_Records_NextBytes(data, n) == first);
    assert(zephyr_AgentInbox_Records_Separator(data, n) == split);
    assert(zephyr_AgentInbox_Records_SingleLine(data, n) == clean);

    int expected = 0;
    if (clean && split > 0 && split + 1 < n)
    {
        if (split == 4 && memcmp(data, "read", 4) == 0) expected = 1;
        if (split == 11 && memcmp(data, "apply_patch", 11) == 0) expected = 2;
    }
    assert(zephyr_AgentInbox_Records_Classify(data, n) == expected);
}

static void check_inbox(uint8_t *page, size_t size)
{
    check_inbox_line(NULL, 0);
    for (size_t n = 0; n <= 273; n++)
    {
        // For each length place the first or last byte against a guard.
        // Include misses, repeated hits and separators in private arguments.
        for (int side = 0; side < 2; side++)
        {
            uint8_t *data = side == 0 ? page : page + size - n;
            if (n > 0) memset(data, 'x', n);
            check_inbox_line(data, (int32_t)n);
            if (n == 0) continue;
            data[n / 2] = '\n';
            check_inbox_line(data, (int32_t)n);
            data[0] = data[n - 1] = '\n';
            check_inbox_line(data, (int32_t)n);
            memset(data, 'x', n);
            data[n - 1] = ' ';
            data[n / 3] = '\t';
            check_inbox_line(data, (int32_t)n);
        }
    }

    const char *requests[] = { "read x", "apply_patch\tpending diff" };
    for (size_t i = 0; i < sizeof requests / sizeof requests[0]; i++)
    {
        size_t n = strlen(requests[i]);
        uint8_t *data = page + size - n;
        memcpy(data, requests[i], n);
        for (size_t at = 0; at < n; at++)
        {
            uint8_t original = data[at];
            for (int byte = 0; byte <= UINT8_MAX; byte++)
            {
                data[at] = (uint8_t)byte;
                check_inbox_line(data, (int32_t)n);
            }
            data[at] = original;
        }
    }
}

static void check_plan(const uint8_t *decisions, int32_t count)
{
    bool valid = true;
    for (int32_t i = 0; i < count; i++)
    {
        valid &= decisions[i] == 1 || decisions[i] == 2;
    }
    assert(zephyr_AgentPlan_ApprovalBatch_Valid(decisions, count) == valid);

    for (int32_t step = -1; step <= count; step++)
    {
        bool known = valid && step >= 0 && step < count;
        bool approved = known && decisions[step] == 1;
        assert(zephyr_AgentPlan_ApprovalBatch_CanRun(decisions, count, step) == approved);
        // The C ABI requires the caller to establish both preconditions.
        if (known) assert(zephyr_AgentPlan_ApprovalBatch_Approved(decisions, count, step) == approved);
    }
}

static void check_plans(uint8_t *page, size_t size)
{
    check_plan(NULL, 0);
    const uint8_t alphabet[] = { 0, 1, 2, 3, UINT8_MAX };
    size_t plans = 1;
    for (int32_t count = 0; count <= 6; count++)
    {
        uint8_t *data = page + size - count;
        for (size_t plan = 0; plan < plans; plan++)
        {
            size_t remaining = plan;
            for (int32_t i = 0; i < count; i++)
            {
                data[i] = alphabet[remaining % sizeof alphabet];
                remaining /= sizeof alphabet;
            }
            check_plan(data, count);
        }
        plans *= sizeof alphabet;
    }

    for (int code = 0; code <= UINT8_MAX; code++)
    {
        // Vary a byte at the far end of a longer approved plan.
        for (int side = 0; side < 2; side++)
        {
            uint8_t *data = side == 0 ? page : page + size - 65;
            memset(data, 1, 65);
            data[side == 0 ? 0 : 64] = (uint8_t)code;
            check_plan(data, 65);
        }
    }
}

static void check_preview(void)
{
    const int32_t original[] = { INT32_MIN, INT32_MAX, -1, 0, 1, -41, 17, 123456789 };
    int32_t jobs[8];
    memcpy(jobs, original, sizeof jobs);
    for (int promote = 0; promote < 8; promote++)
    {
        int32_t expected[8];
        memcpy(expected, original, sizeof expected);
        expected[0] = original[promote];
        expected[promote] = original[0];
        for (int at = 0; at < 8; at++)
        {
            assert(zephyr_Native_WorkQueue_Preview(jobs, 8, promote, at) == expected[at]);
            assert(memcmp(jobs, original, sizeof jobs) == 0);
        }
    }
}

static void check_batch(uint8_t *page, size_t size)
{
    // Every order byte, every overlap distance in both directions, plus
    // adjacent windows. Run once at each edge of an accessible page.
    for (int side = 0; side < 2; side++)
    {
        uint8_t *data = side == 0 ? page : page + size - 8;
        for (int from = 0; from <= 4; from++)
        {
            for (int to = 0; to <= 4; to++)
            {
                int accepted = 0;
                for (int code = 0; code <= UINT8_MAX; code++)
                {
                    const uint8_t original[] = { 0, 253, 5, 99, 0, 11, 255, 11 };
                    uint8_t expected[sizeof original];
                    memcpy(data, original, sizeof original);
                    memcpy(expected, original, sizeof original);
                    int counts[4] = { 0 };
                    for (int i = 0; i < 4; i++)
                    {
                        counts[(code >> (2 * i)) & 3]++;
                    }
                    int valid = counts[0] == 1 && counts[1] == 1 && counts[2] == 1 && counts[3] == 1;
                    if (valid)
                    {
                        for (int i = 0; i < 4; i++)
                        {
                            expected[to + i] = original[from + ((code >> (2 * i)) & 3)];
                        }
                        accepted++;
                    }
                    assert(zephyr_AgentBatch_Dispatch_TrySchedule(data + from, 4, (uint8_t)code,
                                                                 data + to, 8 - to) == valid);
                    assert(memcmp(data, expected, sizeof expected) == 0);
                }
                assert(accepted == 24);
            }
        }
    }
}

static void check_outbox(uint8_t *page, size_t size)
{
    assert(zephyr_AgentOutbox_Pending_Latest(NULL, 0, 0) == -1);
    zephyr_AgentOutbox_Pending_Retire(NULL, 0, 0);
    uint8_t expected[97];
    for (int32_t count = 1; count <= (int32_t)sizeof expected; count++)
    {
        // Put the first or last byte directly against a guard page.
        for (int side = 0; side < 2; side++)
        {
            uint8_t *data = side == 0 ? page : page + size - count;
            for (int32_t used = 0; used < count; used++)
            {
                for (int32_t i = 0; i < count; i++)
                {
                    data[i] = (uint8_t)((i * 7 + used) % 11);
                }
                memcpy(expected, data, (size_t)count);
                uint8_t worker = used % 3 == 0 ? UINT8_MAX : (uint8_t)(used % 11);
                memmove(expected + 1, expected, (size_t)used);
                expected[0] = worker;
                assert(zephyr_AgentOutbox_Pending_Prepend(data, count, used, worker) == used + 1);
                assert(memcmp(data, expected, (size_t)count) == 0);
                int32_t latest = 0;
                for (int32_t i = 1; i <= used; i++)
                {
                    if (expected[i] == worker) latest = i;
                }
                assert(zephyr_AgentOutbox_Pending_Latest(data, used + 1, worker) == latest);
                assert(zephyr_AgentOutbox_Pending_Latest(data, used + 1, 127) == -1);
                memset(expected + used + 1, 0, (size_t)(count - used - 1));
                zephyr_AgentOutbox_Pending_Retire(data, count, used + 1);
                assert(memcmp(data, expected, (size_t)count) == 0);
            }
        }
    }
}

static void check_guard_pages(void)
{
    // Give both buffers their own page, separated and surrounded by
    // inaccessible pages. Any speculative full-vector tail access faults
    // even if it would produce the right scalar result.
    long size = sysconf(_SC_PAGESIZE);
    assert(size >= 2048);
    size_t page = (size_t)size;
    uint8_t *base = mmap(NULL, 5 * page, PROT_NONE, MAP_ANON | MAP_PRIVATE, -1, 0);
    assert(base != MAP_FAILED);
    assert(mprotect(base + page, page, PROT_READ | PROT_WRITE) == 0);
    assert(mprotect(base + 3 * page, page, PROT_READ | PROT_WRITE) == 0);
    check_commands(base + 4 * page);
    check_batch(base + 3 * page, page);
    check_inbox(base + 3 * page, page);
    check_outbox(base + 3 * page, page);
    check_plans(base + 3 * page, page);
    check_tool_names(base + 4 * page);
    memset(base + page, '\n', page);
    assert(mprotect(base + page, page, PROT_READ) == 0);
    for (int32_t length = 0; length <= 273; length++)
    {
        const uint8_t *input = base + 2 * page - length;
        uint8_t *output = base + 4 * page - length;
        if (length != 0)
        {
            memset(output, 1, (size_t)length);
        }
        // Incomplete IDs must not trigger an eight-byte read or store,
        // even when the leading status is valid.
        assert(zephyr_AgentEnvelope_Patch_Acknowledged(output, length) ==
            (length < 9 ? 0 : UINT64_C(0x0101010101010101)));
        assert(zephyr_AgentEnvelope_Patch_TryAcknowledge(output, length, UINT64_MAX) == (length >= 9));
        assert(zephyr_AgentEnvelope_Patch_TrySeal(output, length, UINT64_MAX, 0) == (length > 16));
        if (length > 16)
        {
            assert(zephyr_AgentEnvelope_Patch_Matches(output, length, output + 16, length - 16, UINT64_MAX, 0));
        }
        assert(zephyr_NativeBuffers_Scanner_FirstMarker(input, length, 0) == -1);
        assert(zephyr_NativeBuffers_Scanner_FirstMarker(input, length, '\n') == (length == 0 ? -1 : 0));
        assert(zephyr_AgentEvents_Framing_Completed(input, length) == length);
        zephyr_Buffers_Copy_CopyPrefix(input, length, output, length);
        assert(length == 0 || memcmp(input, output, (size_t)length) == 0);
        assert(zephyr_AgentCommands_Protocol_SameProposal(input, length, output, length) == (length > 0));
        if (length > 0)
        {
            assert(!zephyr_AgentCommands_Protocol_SameProposal(input, length, output + 1, length - 1));
            assert(!zephyr_AgentCommands_Protocol_SameProposal(input + 1, length - 1, output, length));
            for (int32_t i = 0; i < length; i++)
            {
                output[i] ^= 1;
                assert(!zephyr_AgentCommands_Protocol_SameProposal(input, length, output, length));
                output[i] ^= 1;
            }
        }
        assert(zephyr_AgentBufferReview_Transcript_Mask(output, length, length) == length);
        zephyr_Buffers_Redaction_Clear(output, length, length);
        assert(zephyr_AgentStream_ToolOutput_TryAppend(output, length, 0, input, length) == length);
        if (length >= 7)
        {
            assert(zephyr_AgentStream_ToolOutput_AppendReview(output, length, length - 6) == -1);
            assert(memcmp(output, input, (size_t)length) == 0);
            assert(zephyr_AgentStream_ToolOutput_AppendReview(output, length, length - 7) == length);
            assert(memcmp(output + length - 7, "REVIEW\n", 7) == 0);
            memcpy(output + length - 7, input + length - 7, 7);
        }
        assert(length == 0 || memcmp(input, output, (size_t)length) == 0);
        if (length != 0)
        {
            assert(zephyr_AgentStream_ToolOutput_TryAppend(output, length, 1, input, length) == -1);
            assert(memcmp(input, output, (size_t)length) == 0);
        }
        zephyr_AgentStream_ToolOutput_ReserveHeader(output, length, length / 2);
        zephyr_AgentStream_ToolOutput_Mask(output, length, length / 2, length);
        assert(zephyr_AgentStream_ToolOutput_Consume(output, length, length / 2) == length - length / 2);
    }

    uint32_t *end = (uint32_t *)(base + 4 * page);
    for (int32_t length = 0; length <= 273; length++)
    {
        if (length != 0)
        {
            end[-length] = UINT32_MAX;
        }

        assert(zephyr_AgentAccounting_Ledger_Usage(end - length, length) == (int64_t)length * UINT32_MAX);
        assert(zephyr_AgentAccounting_Ledger_Net((const int32_t *)(end - length), length) == -length);
    }
    check_owner_moves(base + 3 * page, page);
    assert(munmap(base, 5 * page) == 0);
}

static void check_replay(void)
{
    const uint64_t expected[] = { 0, 1, 2, UINT32_MAX, UINT64_C(1) << 63, UINT64_MAX };
    const int32_t size = (int32_t)(sizeof expected / sizeof *expected);
    uint64_t actual[sizeof expected / sizeof *expected];
    assert(!zephyr_AgentReplay_ReceiptLog_OutOfOrder(NULL, 0));
    assert(zephyr_AgentReplay_ReceiptLog_First(NULL, 0, 0) == -1);
    assert(zephyr_AgentReplay_ReceiptLog_Agreed(NULL, 0, NULL, 0) == 0);

    for (int32_t i = 0; i < size; i++)
    {
        for (int32_t j = 0; j < size; j++)
        {
            memcpy(actual, expected, sizeof actual);
            actual[i] = expected[j];
            for (int32_t length = 0; length <= size; length++)
            {
                bool conflict = false;
                int32_t first = -1;
                for (int32_t k = 0; k < length; k++)
                {
                    if (k != 0 && actual[k - 1] >= actual[k]) conflict = true;
                    if (first == -1 && actual[k] == expected[j]) first = k;
                }

                assert(zephyr_AgentReplay_ReceiptLog_OutOfOrder(actual, length) == conflict);
                assert(zephyr_AgentReplay_ReceiptLog_First(actual, length, expected[j]) == first);
                for (int32_t count = 0; count <= size; count++)
                {
                    int32_t prefix = length < count ? length : count;
                    if (i != j && i < prefix) prefix = i;
                    assert(zephyr_AgentReplay_ReceiptLog_Agreed(expected, count, actual, length) == prefix);
                    assert(zephyr_AgentReplay_ReceiptLog_Agreed(actual, length, expected, count) == prefix);
                }
            }
        }
    }
}

static void check_buffers(uint32_t x, uint32_t y, uint32_t z)
{
    // Leave canaries on both sides of the supplied destination and check the unused suffix.
    uint8_t input[64], actual[66], expected[66];
    int32_t length = (int32_t)(x % 65);
    int32_t count = (int32_t)(y % ((uint32_t)length + 1));
    for (int i = 0; i < 64; i++)
    {
        input[i] = (uint8_t)(z + (uint32_t)i % 16);
    }
    uint8_t marker = (uint8_t)(z + (x ^ y) % 24);
    const uint8_t *match = memchr(input, marker, (size_t)length);
    int32_t first = match == NULL ? -1 : (int32_t)(match - input);
    assert(zephyr_NativeBuffers_Scanner_FirstMarker(input, length, marker) == first);
    int32_t lines = 0;
    int32_t retryable = 0;
    bool single = length != 0;
    bool seen[256] = { false };
    bool unique = true;
    for (int i = 0; i < length; i++)
    {
        lines += input[i] == '\n';
        retryable += input[i] == 1;
        unique &= !seen[input[i]];
        seen[input[i]] = true;
        single &= input[i] != 0 && input[i] != '\r' && input[i] != '\n';
    }
    assert(zephyr_AgentEvents_Framing_SingleLine(input, length) == single);
    assert(zephyr_AgentEvents_Framing_Completed(input, length) == lines);
    assert(zephyr_AgentQuotas_RunBudget_RetrySlots(input, length, count) ==
        (retryable < count ? retryable : count));
    assert(zephyr_AgentPermissions_ToolBatch_Unique(input, length) == unique);
    const uint8_t blocked[] = { (uint8_t)x, marker, (uint8_t)y };
    bool allowed = !seen[blocked[0]] && !seen[blocked[1]] && !seen[blocked[2]];
    assert(zephyr_AgentPermissions_ToolBatch_Allows(input, length, blocked, 3) == allowed);
    assert(zephyr_AgentPermissions_ToolBatch_Allows(input, length, input, count) == (count == 0));
    int32_t start = (int32_t)(z % ((uint32_t)(length - count) + 1));
    int32_t selected = 0;
    for (int i = start; i < start + count; i++)
    {
        selected += input[i] == '\n';
    }
    assert(zephyr_AgentHandoff_Envelope_Completed(input, length, start, count) == selected);
    if (length >= 2)
    {
        memset(actual, 0xA5, sizeof actual);
        memcpy(expected, actual, sizeof expected);
        expected[1] = 1;
        expected[2] = marker;
        zephyr_AgentHandoff_Envelope_WriteHeader(actual + 1, length, marker);
        assert(memcmp(actual, expected, sizeof actual) == 0);
    }
    if (length >= 3)
    {
        memset(actual, 0xA5, sizeof actual);
        memcpy(actual + 1, input, (size_t)length);
        memcpy(expected, actual, sizeof expected);
        expected[1] = 1;
        expected[2] = input[2];
        assert(zephyr_AgentHandoff_Envelope_Prepare(actual + 1, length) == input[2]);
        assert(memcmp(actual, expected, sizeof actual) == 0);
    }
    bool accepted = memchr(input, 0, (size_t)length) == NULL;
    memset(actual, 0xA5, sizeof actual);
    memcpy(actual + 1, input, (size_t)length);
    memcpy(expected, actual, sizeof expected);
    if (accepted)
    {
        for (int i = 0; i < length; i++)
        {
            if (input[i] == '\n' || input[i] == '\r')
            {
                expected[i + 1] = ' ';
            }
        }
    }
    assert(zephyr_AgentEvents_Normalization_TryFlatten(actual + 1, length) == accepted);
    assert(memcmp(actual, expected, sizeof actual) == 0);
    memset(actual, 0xA5, sizeof actual);
    memset(expected, 0xA5, sizeof expected);
    memcpy(expected + 1, input, (size_t)count);
    zephyr_Buffers_Copy_CopyPrefix(input, count, actual + 1, length);
    assert(memcmp(actual, expected, sizeof actual) == 0);
    memset(expected + 1, '*', (size_t)count);
    assert(zephyr_AgentBufferReview_Transcript_Mask(actual + 1, length, count) == count);
    assert(memcmp(actual, expected, sizeof actual) == 0);
    memset(expected + 1, 0, (size_t)count);
    zephyr_Buffers_Redaction_Clear(actual + 1, length, count);
    assert(memcmp(actual, expected, sizeof actual) == 0);
    memcpy(actual + 1, input, (size_t)length);
    for (int i = 0; i < length; i++)
    {
        expected[i + 1] = input[i] < 32 ? 32 : input[i];
    }
    zephyr_NativeBuffers_Transcript_Flatten(actual + 1, length);
    assert(memcmp(actual, expected, sizeof actual) == 0);
    if (length >= 2)
    {
        uint8_t verdict = (uint8_t)z;
        zephyr_AgentProofs_Accounting_Record(actual + 1, length, verdict);
        expected[1] = 2;
        expected[2] = verdict;
        assert(memcmp(actual, expected, sizeof actual) == 0);
    }

    int16_t statuses[] = { INT16_MIN, -1, 0, INT16_MAX };
    int32_t row = (int32_t)(z % 4);
    assert(zephyr_NativeBuffers_Records_ReadStatus(statuses, 4, row) == statuses[row]);
    int16_t history[] = { INT16_MIN, -1, (int16_t)x, 0, INT16_MAX, (int16_t)y, (int16_t)z };
    int16_t low = history[x % 7];
    int16_t high = history[y % 7];
    if (low > high)
    {
        int16_t swap = high;
        high = low;
        low = swap;
    }
    int32_t latest = -1;
    for (int32_t i = 0; i < 7; i++)
    {
        if (history[i] >= low && history[i] <= high) latest = i;
    }
    assert(latest >= 0);
    assert(zephyr_NativeBuffers_Records_LatestStatus(history, 7, low, high) == latest);
    uint64_t owners[] = { UINT64_MAX, 0, 1, (uint64_t)x << 32 };
    uint64_t reference[4];
    memcpy(reference, owners, sizeof owners);
    uint64_t replacement = ((uint64_t)y << 32) | z;
    assert(zephyr_NativeBuffers_Records_ReplaceOwner(owners, 4, row, replacement) == reference[row]);
    reference[row] = replacement;
    assert(memcmp(owners, reference, sizeof owners) == 0);
}

// The C compiler independently chooses the natural layout. This receipt
// spans both integer return registers and uses all eight input slots.
_Static_assert(sizeof(struct zephyr_NativeTuples_Receipt_Stamp_result) == 16, "receipt size");
_Static_assert(offsetof(struct zephyr_NativeTuples_Receipt_Stamp_result, item5) == 8, "tick offset");
_Static_assert(offsetof(struct zephyr_AgentDecisions_Planner_Reserve_result, item2) == 4, "charge offset");

static void check_decisions(uint32_t x, uint32_t y, uint32_t z)
{
    int32_t tokens = (int32_t)(x & INT32_MAX);
    int32_t slots = (int32_t)(y % 8);
    int32_t estimate = (int32_t)z;
    bool approved = (x & 1) != 0;
    bool run = approved && slots > 0 && estimate > 0 && estimate <= tokens;
    assert(zephyr_AgentDecisions_Planner_Allowed(tokens, slots, approved, estimate) == run);
    struct zephyr_AgentDecisions_Planner_Reserve_result reservation =
        zephyr_AgentDecisions_Planner_Reserve(tokens, slots, approved, estimate);
    assert(reservation.item1 == run && reservation.item2 == (run ? estimate : 0));
    assert(reservation.item3 == tokens - reservation.item2 && reservation.item4 == slots - run);
    int32_t actual = (int32_t)(y % ((uint32_t)reservation.item2 + 1));
    struct zephyr_AgentDecisions_Planner_Settle_result balance =
        zephyr_AgentDecisions_Planner_Settle(reservation.item2, reservation.item3, actual);
    assert(balance.item1 == reservation.item2 - actual && balance.item2 == tokens - actual);

    int32_t costs[] = { 1, (int32_t)(z % 128), estimate, (int32_t)y, INT32_MAX };
    int32_t length = (int32_t)(z % 6);
    int32_t count = 0;
    int64_t used = 0;
    while (count < length && count < slots && costs[count] > 0 && used + costs[count] <= tokens)
    {
        used += costs[count++];
    }
    struct zephyr_AgentDecisions_Planner_Prefix_result plan =
        zephyr_AgentDecisions_Planner_Prefix(tokens, slots, costs, length);
    assert(plan.item1 == count && plan.item2 == used && plan.item3 == tokens - used);

    int8_t status = (y & 16) ? 0 : (int8_t)z;
    uint16_t channel = (uint16_t)x;
    uint32_t reviewed = (y & 32) ? z : x;
    uint32_t head = (y & 64) ? z : y;
    bool canceled = (y & 128) != 0;
    int64_t tick = (int64_t)(((uint64_t)x << 32) | y);
    struct zephyr_NativeTuples_Receipt_Stamp_result receipt =
        zephyr_NativeTuples_Receipt_Stamp(status, channel, z, reviewed, head, approved, tick, canceled);
    assert(receipt.item1 == (approved && !canceled && status == 0 && reviewed == z && head == z));
    assert(receipt.item2 == status && receipt.item3 == channel && receipt.item4 == z && receipt.item5 == tick);
}

static void check(uint32_t x, uint32_t y, uint32_t z)
{
    check_envelope(x, y, z);
    check_decisions(x, y, z);
    check_buffers(x, y, z);
    uint32_t charges[] = { x, y, z, ~x, ~y, ~z };
    int32_t adjustments[] = { (int32_t)x, (int32_t)y, (int32_t)z, INT32_MAX, INT32_MIN, -1 };
    int32_t ledger_size = (int32_t)(z % 7);
    int64_t used = 0, net = 0;
    for (int i = 0; i < ledger_size; i++)
    {
        used += charges[i];
        net += adjustments[i];
    }
    assert(zephyr_AgentAccounting_Ledger_Usage(charges, ledger_size) == used);
    assert(zephyr_AgentAccounting_Ledger_Net(adjustments, ledger_size) == net);
    assert(zephyr_AgentProofs_Accounting_Balance((int32_t)y, adjustments, ledger_size) == (int64_t)(int32_t)y - net);
    uint64_t tokens = (uint64_t)x + y + z + (x ^ y) + (y ^ z) + (x ^ z) + ~y + ~z;
    assert(zephyr_AgentAccounting_Charges_Tokens(x, y, z, x ^ y, y ^ z, x ^ z, ~y, ~z) == tokens);
    int64_t correction = ((int64_t)(x & INT32_MAX) << 32) | y;
    if (z & 1u)
    {
        correction = -correction;
    }
    int64_t workers = z | 1u;
    assert(zephyr_AgentAccounting_Charges_PerWorker(correction, workers) == correction / workers);
    int exponent = (int)(z % 64);
    uint64_t window = (uint64_t)correction & (UINT64_MAX << exponent);
    assert((uint64_t)zephyr_AgentAccounting_Charges_WindowStart(correction, exponent) == window);
    int32_t capacity = (int32_t)(x & INT32_MAX);
    int32_t spent = (int32_t)(y % ((uint32_t)capacity + 1u));
    int32_t requested = (int32_t)(z & INT32_MAX);
    int64_t total = (int64_t)spent + requested;
    int32_t grant = total > capacity ? capacity - spent : requested;
    assert(zephyr_Native_Admission_Reserve(capacity, spent, requested) == grant);
    int32_t remaining = requested <= capacity ? capacity - requested : capacity;
    assert(zephyr_ServiceKernels_Inventory_TryReserve(capacity, requested) == remaining);
    if (spent > 0)
    {
        assert(zephyr_ServiceKernels_Inventory_Debit(capacity, spent) == capacity - spent);
    }

    uint32_t batch = y | 1u;
    uint64_t batches = ((uint64_t)x + batch - 1) / batch;
    assert(zephyr_Native_Admission_BatchCount(x, batch) == batches);
    assert(zephyr_Native_Admission_Slot(x) == x % 1024);
    assert(zephyr_Native_Admission_Sequence(x, y) == (uint64_t)x * 4294967296ULL + y);
    int32_t score = (int32_t)(z % 300) - 100;
    int32_t priority = score <= 0 ? 0 : score >= 100 ? 100 : score;
    assert(zephyr_Native_Admission_Priority(score) == priority);

    assert(zephyr_ServiceKernels_Ranges_Midpoint(x, y) == ((uint64_t)x + y) / 2);
    int32_t size = capacity | 1;
    int32_t index = (int32_t)(z % (uint32_t)size);
    assert(zephyr_ServiceKernels_Ranges_RingSuccessor(index, size) == (index + 1) % size);
    int32_t target = (int32_t)(x % 101);
    int32_t current = (int32_t)(y % (uint32_t)(target + 1));
    assert(zephyr_ControlFlow_Ramp_FinishRollout(current, target) == target);

    assert(zephyr_AgentPolicies_ToolPolicy_Grant(x, y, z) == (x & y & z));
    bool write = (z & 1u) != 0;
    bool protected_workspace = (z & 2u) != 0;
    bool approved = (z & 4u) != 0;
    bool dry_run = (z & 8u) != 0;
    bool allow = !write || (!dry_run && (!protected_workspace || approved));
    assert(zephyr_AgentPolicies_ToolPolicy_Allow(write, protected_workspace, approved, dry_run) == allow);
    bool can_merge = capacity <= requested && approved && !protected_workspace && !dry_run;
    assert(zephyr_AgentPolicies_PatchReview_CanAutoMerge(
        capacity, requested, approved, protected_workspace, dry_run) == can_merge);

    int32_t head = (int32_t)(x % INT32_MAX);
    int32_t reviewed = write ? head : head + 1;
    bool current_review = reviewed == head;
    bool eligible = current_review && can_merge && approved && !dry_run;
    assert(zephyr_AgentRules_Review_Current(reviewed, head) == current_review);
    assert(zephyr_AgentRules_Review_Eligible(reviewed, head, can_merge, approved, dry_run) == eligible);
    assert(zephyr_AgentRules_Review_Preview(reviewed, head, can_merge, approved, dry_run) == eligible);
    assert(zephyr_AgentRules_Review_NextRevision(head, head, true, true, false) == head + 1);
}

int main(void)
{
    uint32_t delay = 100;
    for (int attempt = 0; attempt <= UINT8_MAX; attempt++)
    {
        assert(zephyr_Native_Admission_RetryDelayMs((uint8_t)attempt) == delay);
        delay = delay < 30000 ? delay * 2 : 60000;
    }

    check_copy_boundaries();
    check_reductions();
    check_search();
    check_allowance();
    check_dispatch();
    check_telemetry();
    check_leases();
    check_replay();
    check_stream();
    check_guard_pages();
    check_preview();
    assert(zephyr_AgentAccounting_Charges_PerWorker(INT64_MIN, 1) == INT64_MIN);
    assert(zephyr_AgentAccounting_Charges_WindowStart(-1, 63) == INT64_MIN);
    assert(zephyr_NativeBuffers_Scanner_FirstMarker(NULL, 0, 0) == -1);
    const uint32_t edges[] = {0, 1, 2, 99, 100, 1023, 1024, INT32_MAX, 0x80000000u, UINT32_MAX};
    const unsigned count = sizeof edges / sizeof *edges;
    for (unsigned i = 0; i < count; i++)
    {
        for (unsigned j = 0; j < count; j++)
        {
            for (unsigned k = 0; k < count; k++)
            {
                check(edges[i], edges[j], edges[k]);
            }
        }
    }

    uint32_t state = 2026;
    for (unsigned i = 0; i < 100000; i++)
    {
        uint32_t x = next(&state);
        uint32_t y = next(&state);
        uint32_t z = next(&state);
        check(x, y, z);
    }

    printf("Native checks passed for %u input triples and 16777216 tool/permission pairs.\n",
           100000 + count * count * count);
    return 0;
}
