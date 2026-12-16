using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace SocialAgent.Data;

/// <summary>
/// Writes a <see cref="DateTimeOffset"/> at offset zero, as the same instant. Npgsql refuses to
/// write any other offset to <c>timestamptz</c> and throws, which fails the whole SaveChanges.
/// </summary>
/// <remarks>
/// Timestamps come from other people's clients: a Bluesky record's <c>createdAt</c> is whatever
/// the author's app wrote, and one reply stamped <c>+01:00</c> stopped every Bluesky notification
/// from being stored, poll after poll, because the failed batch was fetched again each time.
/// </remarks>
public sealed class UtcDateTimeOffsetConverter() : ValueConverter<DateTimeOffset, DateTimeOffset>(
    value => value.ToUniversalTime(),
    value => value);
