namespace CloudLitePlayer.Models;

/// <summary>Source-scoped identity. QQ songmid wins over numeric IDs; cloud songs also belong to their owner.</summary>
public readonly record struct TrackKey(MusicSource Source, long NumericId, string? ExternalId, long CloudOwnerId = 0, TrackItem? UnidentifiedTrack = null)
{
    public static TrackKey From(TrackItem t)
    {
        ArgumentNullException.ThrowIfNull(t);
        if (t.Source == MusicSource.QQ && !string.IsNullOrWhiteSpace(t.ExternalId))
            return new(t.Source, 0, t.ExternalId.Trim());
        if (t.Id != 0)
            return new(t.Source, t.Id, null, t.Source == MusicSource.Netease ? t.CloudOwnerId : 0);
        // No provider identity: only this exact object can match. Never persist this fallback.
        return new(t.Source, 0, null, 0, t);
    }
}
