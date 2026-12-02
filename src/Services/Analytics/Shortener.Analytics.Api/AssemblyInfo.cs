using System.Runtime.CompilerServices;

// Exposes internal persistence and messaging types (ProcessedEvent,
// IClickStorage, EfClickStore's internal test constructor,
// RabbitMqChannelResilience, and consumer test seams) to the unit test
// project, without making them part of the service's public API surface.
[assembly: InternalsVisibleTo("Shortener.Analytics.UnitTests")]
