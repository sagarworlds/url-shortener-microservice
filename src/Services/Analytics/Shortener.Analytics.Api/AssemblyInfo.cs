using System.Runtime.CompilerServices;

// Exposes internal persistence types (ProcessedEvent, IClickStorage, and
// EfClickStore's internal test constructor) to the unit test project,
// without making them part of the service's public API surface.
[assembly: InternalsVisibleTo("Shortener.Analytics.UnitTests")]
