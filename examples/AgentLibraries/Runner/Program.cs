using System;
using AgentRunner;

foreach (var (approved, remaining, requested, expected) in new[]
{
    (true, 1_000, 125, 875),
    (true, 250_000, 250_000, 0),
    (false, 1_000, 125, 1_000),
    (true, 1_000, 1_001, 1_000),
    (true, int.MaxValue, 250_001, int.MaxValue),
    (true, int.MaxValue, int.MinValue, int.MaxValue)
})
{
    int result = Reservations.Reserve(approved, remaining, requested);
    if (result != expected)
    {
        throw new InvalidOperationException($"Expected {expected} remaining tokens, found {result}.");
    }
}

Console.WriteLine("AgentRunner verified reference passed six reservation scenarios.");
