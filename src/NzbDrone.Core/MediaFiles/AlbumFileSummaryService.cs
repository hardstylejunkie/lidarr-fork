using System;
using System.Collections.Generic;
using System.Linq;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.Music;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;

namespace NzbDrone.Core.MediaFiles
{
    public class AlbumFileSummary
    {
        public QualityModel Quality { get; set; }
        public int QualityWeight { get; set; }
        public bool QualityCutoffNotMet { get; set; }
        public string ReleaseGroup { get; set; }
        public List<CustomFormat> CustomFormats { get; set; } = new List<CustomFormat>();
        public int CustomFormatScore { get; set; }
    }

    public interface IAlbumFileSummaryService
    {
        Dictionary<int, AlbumFileSummary> GetSummariesByArtist(Artist artist);
    }

    public class AlbumFileSummaryService : IAlbumFileSummaryService
    {
        private readonly IMediaFileService _mediaFileService;
        private readonly ICustomFormatService _formatService;
        private readonly ICustomFormatCalculationService _formatCalculator;
        private readonly IUpgradableSpecification _upgradableSpecification;

        public AlbumFileSummaryService(IMediaFileService mediaFileService,
                                       ICustomFormatService formatService,
                                       ICustomFormatCalculationService formatCalculator,
                                       IUpgradableSpecification upgradableSpecification)
        {
            _mediaFileService = mediaFileService;
            _formatService = formatService;
            _formatCalculator = formatCalculator;
            _upgradableSpecification = upgradableSpecification;
        }

        public Dictionary<int, AlbumFileSummary> GetSummariesByArtist(Artist artist)
        {
            var result = new Dictionary<int, AlbumFileSummary>();
            var profile = artist.QualityProfile?.Value;
            var allFormats = _formatService.All();
            var files = _mediaFileService.GetFilesByArtist(artist.Id);

            foreach (var albumFiles in files.GroupBy(f => f.AlbumId))
            {
                var perFile = albumFiles.Select(f => new
                {
                    File = f,
                    Formats = _formatCalculator.ParseCustomFormat(f, artist, allFormats),
                    Weight = QualityWeight(f.Quality, profile)
                }).ToList();

                // An album is only as upgradable as its weakest file: surface the
                // lowest quality and the lowest format score. Formats are the union
                // so nothing a file matched is hidden.
                var weakest = perFile.OrderBy(x => x.Weight).First();

                result[albumFiles.Key] = new AlbumFileSummary
                {
                    Quality = weakest.File.Quality,
                    QualityWeight = weakest.Weight,
                    QualityCutoffNotMet = profile != null && perFile.Any(x => _upgradableSpecification.QualityCutoffNotMet(profile, x.File.Quality)),
                    CustomFormatScore = perFile.Min(x => profile?.CalculateCustomFormatScore(x.Formats) ?? 0),
                    CustomFormats = perFile.SelectMany(x => x.Formats).DistinctBy(f => f.Id).OrderBy(f => f.Name).ToList(),
                    ReleaseGroup = perFile
                        .Select(x => TrackFileReleaseInfo.ResolveReleaseGroup(x.File))
                        .Where(g => g.IsNotNullOrWhiteSpace())
                        .GroupBy(g => g)
                        .OrderByDescending(g => g.Count())
                        .ThenBy(g => g.Key)
                        .Select(g => g.Key)
                        .FirstOrDefault()
                };
            }

            return result;
        }

        // The profile's own order (QualityModelComparer) as one number, which the album table sorts by: a better revision
        // never lifts a quality above the next one.
        private static int QualityWeight(QualityModel quality, QualityProfile profile)
        {
            if (quality == null)
            {
                return 0;
            }

            var rank = profile?.Items == null || profile.Items.Empty()
                ? Quality.DefaultQualityDefinitions.Single(q => q.Quality == quality.Quality).Weight
                : profile.GetIndex(quality.Quality).Index;

            return (rank * 100) + (Math.Min(quality.Revision.Real, 9) * 10) + Math.Min(quality.Revision.Version, 9);
        }
    }
}
