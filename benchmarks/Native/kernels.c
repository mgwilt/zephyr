// The driver is a separate translation unit. Both implementations use
// identical function signatures, call sites and valid input domains.
#include "kernels.h"

static int32_t reserve(int32_t capacity, int32_t spent, int32_t requested)
{
    int32_t remaining = capacity - spent;
    return requested < remaining ? requested : remaining;
}

static plan prefix(int32_t budget, int32_t slots, const int32_t *items, int32_t length)
{
    int32_t count = 0;
    int32_t remaining = budget;
    while (count < length && count < slots && items[count] > 0 && items[count] <= remaining)
    {
        remaining -= items[count];
        count++;
    }

    return (plan){ count, budget - remaining, remaining };
}

static int32_t first_marker(const uint8_t *record, int32_t length, uint8_t marker)
{
    for (int32_t i = 0; i < length; i++)
    {
        if (record[i] == marker)
        {
            return i;
        }
    }

    return -1;
}

static int32_t completed(const uint8_t *batch, int32_t length)
{
    int32_t lines = 0;
    for (int32_t i = 0; i < length; i++)
    {
        lines += batch[i] == '\n';
    }

    return lines;
}

static int64_t usage(const uint32_t *tokens, int32_t length)
{
    int64_t total = 0;
    for (int32_t i = 0; i < length; i++)
    {
        total += tokens[i];
    }

    return total;
}

// The verified function requires disjoint spans with length <= capacity.
static void copy(const uint8_t *restrict source, int32_t length, uint8_t *restrict destination, int32_t capacity)
{
    (void)capacity;
    for (int32_t i = 0; i < length; i++)
    {
        destination[i] = source[i];
    }
}

const struct kernels reference = { reserve, prefix, first_marker, completed, usage, copy };
const struct kernels verified = {
    zephyr_Native_Admission_Reserve,
    zephyr_AgentDecisions_Planner_Prefix,
    zephyr_NativeBuffers_Scanner_FirstMarker,
    zephyr_AgentEvents_Framing_Completed,
    zephyr_AgentAccounting_Ledger_Usage,
    zephyr_Buffers_Copy_CopyPrefix
};
