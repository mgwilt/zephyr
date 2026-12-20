using System;
using CheckedBoundary;

int remaining = Reservations.ReserveChecked(10, 4);
Console.WriteLine($"Remaining units after a valid request = {remaining}");
try
{
    Reservations.ReserveChecked(remaining, 7);
    return 1;
}
catch (ArgumentException)
{
    Console.WriteLine("Rejected a reservation above the available quantity.");
    return remaining == 6 ? 0 : 1;
}
