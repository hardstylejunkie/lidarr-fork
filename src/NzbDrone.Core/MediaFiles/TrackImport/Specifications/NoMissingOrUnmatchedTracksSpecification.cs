using System.IO;
using System.Linq;
using NLog;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Download;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.MediaFiles.TrackImport.Specifications
{
    public class NoMissingOrUnmatchedTracksSpecification : IImportDecisionEngineSpecification<LocalAlbumRelease>
    {
        private readonly Logger _logger;

        public NoMissingOrUnmatchedTracksSpecification(Logger logger)
        {
            _logger = logger;
        }

        public Decision IsSatisfiedBy(LocalAlbumRelease item, DownloadClientItem downloadClientItem)
        {
            if (!item.NewDownload)
            {
                return Decision.Accept();
            }

            var unmatched = item.TrackMapping.LocalExtra.Count;

            if (unmatched > item.AllowedUnmatchedFiles)
            {
                _logger.Debug("This release has {0} track files that have not been matched. Skipping {1}", unmatched, item);
                return Decision.Reject("Has unmatched tracks");
            }

            if (unmatched > 0)
            {
                // a hidden/bonus track that's on no tracklist: import the release, leave the file where it is
                _logger.Debug("Ignoring {0} file(s) not on {1}, they will be left in place: {2}",
                              unmatched,
                              item.AlbumRelease,
                              string.Join(", ", item.TrackMapping.LocalExtra.Select(x => Path.GetFileName(x.Path))));
            }

            if (item.TrackMapping.MBExtra.Count > 0)
            {
                if (item.MissingTracksCoveredByExistingFiles)
                {
                    _logger.Debug("{0} track(s) not in this download already have files on {1}, keeping those and importing the rest",
                                  item.TrackMapping.MBExtra.Count,
                                  item.AlbumRelease);
                    return Decision.Accept();
                }

                _logger.Debug("This release is missing tracks. Skipping {0}", item);
                return Decision.Reject("Has missing tracks");
            }

            return Decision.Accept();
        }
    }
}
