using System.Collections.Generic;
using System.Linq;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.MediaFiles.TrackImport.Identification
{
    public enum ReleaseMatchTier
    {
        // every track on the release matched and no files left over (beyond the small allowance)
        Complete = 0,

        // the files are a subset of the monitored release and every track they don't cover already has a file,
        // so importing upgrades those tracks in place and keeps the rest
        FilledByExistingFiles = 1,

        // complete, but for a release with fewer tracks than the album currently has on disk
        DropsExistingTracks = 2,

        // missing tracks, too many unmatched files or not a close enough match
        Incomplete = 3
    }

    public static class ReleaseMatchTiering
    {
        public const double AlbumThreshold = 0.20;
        public const double TrackThreshold = 0.40;

        // A new download may carry a few files that are on no MusicBrainz tracklist (hidden or
        // bonus tracks). Allow one per ten files; they are left in place rather than imported.
        public static int AllowedUnmatchedFiles(int fileCount)
        {
            return fileCount / 10;
        }

        public static bool IsCloseEnough(Distance distance, TrackMapping mapping)
        {
            if (distance.NormalizedDistanceExcluding(new List<string> { "missing_tracks", "unmatched_tracks" }) > AlbumThreshold)
            {
                return false;
            }

            var worstTrack = mapping.Mapping.Values
                .Select(x => x.Item2.NormalizedDistance())
                .DefaultIfEmpty(1.0)
                .Max();

            return worstTrack <= TrackThreshold;
        }

        public static ReleaseMatchTier GetTier(int fileCount, TrackMapping mapping, Distance distance, AlbumRelease release, int filesOnMonitoredRelease)
        {
            if (mapping.Mapping.Count == 0 ||
                mapping.LocalExtra.Count > AllowedUnmatchedFiles(fileCount) ||
                !IsCloseEnough(distance, mapping))
            {
                return ReleaseMatchTier.Incomplete;
            }

            if (mapping.MBExtra.Count == 0)
            {
                return release.Monitored || release.TrackCount >= filesOnMonitoredRelease
                    ? ReleaseMatchTier.Complete
                    : ReleaseMatchTier.DropsExistingTracks;
            }

            if (release.Monitored && mapping.MBExtra.All(x => x.HasFile))
            {
                return ReleaseMatchTier.FilledByExistingFiles;
            }

            return ReleaseMatchTier.Incomplete;
        }

        public static bool IsBetter(ReleaseMatchTier tier, double distance, ReleaseMatchTier bestTier, double bestDistance)
        {
            return tier < bestTier || (tier == bestTier && distance < bestDistance);
        }
    }
}
