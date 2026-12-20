#define _POSIX_C_SOURCE 200809L
#include "kernels.h"
#include <inttypes.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

enum { samples = 11, bytes = 512, entries = 256, tools = 16 };
static uint8_t batch[bytes];
static uint8_t destination[bytes];
static uint32_t tokens[entries];
static int32_t estimates[tools];

static uint64_t now(void)
{
    struct timespec ts;
    if (clock_gettime(CLOCK_MONOTONIC, &ts) != 0)
    {
        perror("clock_gettime");
        exit(1);
    }

    return (uint64_t)ts.tv_sec * UINT64_C(1000000000) + (uint64_t)ts.tv_nsec;
}

static uint64_t reserve(const struct kernels *code, uint32_t calls)
{
    uint64_t total = 0;
    for (uint32_t i = 0; i < calls; i++)
    {
        total += code->reserve(4096, i & 4095, (i * 37) & 4095);
    }

    return total;
}

static uint64_t prefix(const struct kernels *code, uint32_t calls)
{
    uint64_t total = 0;
    for (uint32_t i = 0; i < calls; i++)
    {
        plan result = code->prefix(32 + (i & 127), tools, estimates, tools);
        total += result.item1 + 3 * result.item2 + 7 * result.item3;
    }

    return total;
}

static uint64_t first_marker(const struct kernels *code, uint32_t calls)
{
    uint64_t total = 0;
    for (uint32_t i = 0; i < calls; i++)
    {
        total += code->first_marker(batch, bytes, 0);
    }

    return total;
}

static uint64_t records(const struct kernels *code, uint32_t calls)
{
    // Start at different offsets within a record. The next newline can
    // be in any of the first 47 positions, including the very first byte.
    uint64_t total = 0;
    for (uint32_t i = 0; i < calls; i++)
    {
        int offset = i % 47;
        total += code->first_marker(batch + offset, bytes - offset, '\n');
    }

    return total;
}

static uint64_t absent(const struct kernels *code, uint32_t calls)
{
    uint64_t total = 0;
    for (uint32_t i = 0; i < calls; i++)
    {
        total += 1 + code->first_marker(batch, bytes, '!');
    }

    return total;
}

static uint64_t completed(const struct kernels *code, uint32_t calls)
{
    uint64_t total = 0;
    for (uint32_t i = 0; i < calls; i++)
    {
        total += code->completed(batch, bytes);
    }

    return total;
}

static uint64_t usage(const struct kernels *code, uint32_t calls)
{
    uint64_t total = 0;
    for (uint32_t i = 0; i < calls; i++)
    {
        total += (uint64_t)code->usage(tokens, entries);
    }

    return total;
}

static uint64_t copy(const struct kernels *code, uint32_t calls)
{
    uint64_t total = 0;
    for (uint32_t i = 0; i < calls; i++)
    {
        code->copy(batch, bytes, destination, bytes);
        total += destination[i & (bytes - 1)];
    }

    return total;
}

struct scenario
{
    const char *name;
    uint32_t calls;
    uint64_t (*run)(const struct kernels *, uint32_t);
};

static int compare(const void *left, const void *right)
{
    uint64_t x = *(const uint64_t *)left, y = *(const uint64_t *)right;
    return (x > y) - (x < y);
}

static uint64_t time_calls(const struct scenario *test, const struct kernels *code, uint32_t calls, uint64_t *elapsed)
{
    memset(destination, 0xa5, bytes);
    uint64_t start = now();
    uint64_t result = test->run(code, calls);
    *elapsed = now() - start;
    if (test->run == copy && memcmp(batch, destination, bytes) != 0)
    {
        fprintf(stderr, "Unexpected bytes after copy.\n");
        exit(1);
    }

    return result;
}

static void measure(const struct scenario *test, bool smoke)
{
    uint32_t calls = smoke ? 4096 : test->calls;
    uint64_t actual[samples], expected[samples], checksum = 0;
    int count = smoke ? 1 : samples;

    // Discard a warm-up pair. Alternate which implementation runs first.
    for (int i = -1; i < count; i++)
    {
        int slot = i < 0 ? 0 : i;
        uint64_t value;
        if (i % 2 == 0)
        {
            checksum = time_calls(test, &reference, calls, &expected[slot]);
            value = time_calls(test, &verified, calls, &actual[slot]);
        }
        else
        {
            value = time_calls(test, &verified, calls, &actual[slot]);
            checksum = time_calls(test, &reference, calls, &expected[slot]);
        }

        if (checksum != value || actual[slot] == 0 || expected[slot] == 0)
        {
            fprintf(stderr, "Invalid result for %s.\n", test->name);
            exit(1);
        }
    }

    qsort(expected, count, sizeof(uint64_t), compare);
    qsort(actual, count, sizeof(uint64_t), compare);
    double c = (double)expected[count / 2] / calls;
    double zephyr = (double)actual[count / 2] / calls;
    printf("    {\"name\":\"%s\",\"calls\":%" PRIu32 ",\"checksum\":%" PRIu64
        ",\"cNanoseconds\":%.3f,\"zephyrNanoseconds\":%.3f,\"ratio\":%.3f}", test->name, calls, checksum, c, zephyr, zephyr / c);
}

int main(int argc, char **argv)
{
    bool smoke = argc == 2 && strcmp(argv[1], "--smoke") == 0;
    if (!smoke && argc != 1)
    {
        fputs("Usage: throughput [--smoke]\n", stderr);
        return 2;
    }

    for (int i = 0; i < bytes; i++)
    {
        batch[i] = i % 47 == 0 ? '\n' : (uint8_t)('a' + i % 26);
    }
    batch[bytes - 1] = 0;
    for (int i = 0; i < entries; i++)
    {
        tokens[i] = (uint32_t)i * 2654435761u;
    }
    for (int i = 0; i < tools; i++)
    {
        estimates[i] = 1 + (i * 7) % 14;
    }

    const struct scenario tests[] = {
        { "Reserve", 8000000, reserve },
        { "Prefix", 500000, prefix },
        { "FirstMarker", 100000, first_marker },
        { "FirstMarkerRecords", 200000, records },
        { "FirstMarkerAbsent", 100000, absent },
        { "Completed", 100000, completed },
        { "Usage", 200000, usage },
        { "CopyPrefix", 200000, copy }
    };
    printf("{\n  \"samples\": %d,\n  \"results\": [\n", smoke ? 1 : samples);
    for (size_t i = 0; i < sizeof(tests) / sizeof(tests[0]); i++)
    {
        if (i != 0)
        {
            puts(",");
        }

        measure(&tests[i], smoke);
    }
    puts("\n  ]\n}");
    return 0;
}
