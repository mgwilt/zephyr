#pragma once

#include "policy.h"

typedef struct zephyr_AgentDecisions_Planner_Prefix_result plan;

struct kernels
{
    int32_t (*reserve)(int32_t capacity, int32_t spent, int32_t requested);
    plan (*prefix)(int32_t budget, int32_t slots, const int32_t *items, int32_t length);
    int32_t (*first_marker)(const uint8_t *record, int32_t length, uint8_t marker);
    int32_t (*completed)(const uint8_t *batch, int32_t length);
    int64_t (*usage)(const uint32_t *tokens, int32_t length);
    void (*copy)(const uint8_t *source, int32_t length, uint8_t *destination, int32_t capacity);
};

extern const struct kernels reference;
extern const struct kernels verified;
