import React from 'react';
import { MusicSource, TrackArtist, TrackItem } from '../types';

export function extractTrackArtists(track: TrackItem): TrackArtist[] {
  if (track.artistList?.length) return track.artistList;
  return (track.artists || '')
    .split('/')
    .map((name) => name.trim())
    .filter(Boolean)
    .map((name, i) => ({
      name,
      source: track.source,
      id: i ? 0 : track.primaryArtistId || 0,
      externalId: i ? '' : track.externalArtistId || '',
    }));
}

export function extractNamedArtists(artistText: string, source: MusicSource): TrackArtist[] {
  return (artistText || '')
    .split('/')
    .map((name) => name.trim())
    .filter(Boolean)
    .map((name) => ({ name, source, id: 0, externalId: '' }));
}

interface ArtistLinksProps {
  track?: TrackItem | null;
  artistText?: string;
  source?: MusicSource;
  onOpenArtist: (artist: TrackArtist) => void;
  className?: string;
}

/**
 * Renders clickable multi-artist names (split cleanly on '/') matching TrackTable's
 * hover color-brighten style without underlines. Local tracks stay non-interactive.
 */
export const ArtistLinks: React.FC<ArtistLinksProps> = ({
  track,
  artistText,
  source,
  onOpenArtist,
  className = '',
}) => {
  const effectiveSource = track?.source ?? source ?? 'Netease';
  const artists = track ? extractTrackArtists(track) : extractNamedArtists(artistText || '', effectiveSource);
  const clickable = effectiveSource !== 'Local';

  if (artists.length === 0) return null;

  return (
    <span className={className}>
      {artists.map((ar, i) => (
        <React.Fragment key={`${ar.source}-${ar.id}-${ar.externalId}-${ar.name}-${i}`}>
          {i > 0 && <span className="opacity-70"> / </span>}
          {clickable ? (
            <span
              role="button"
              tabIndex={0}
              title={`查看艺人 · ${ar.name}`}
              onClick={(e) => {
                e.stopPropagation();
                onOpenArtist(ar);
              }}
              onKeyDown={(e) => {
                if (e.key === 'Enter' || e.key === ' ') {
                  e.preventDefault();
                  e.stopPropagation();
                  onOpenArtist(ar);
                }
              }}
              className="hover:text-[var(--text-primary)] transition-colors cursor-pointer"
            >
              {ar.name}
            </span>
          ) : (
            <span>{ar.name}</span>
          )}
        </React.Fragment>
      ))}
    </span>
  );
};
