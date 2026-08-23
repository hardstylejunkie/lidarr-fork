using System;
using System.Collections.Generic;
using System.Linq;
using FizzWare.NBuilder;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.MediaFiles.TrackImport.Identification;
using NzbDrone.Core.MediaFiles.TrackImport.Specifications;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.MediaFiles.TrackImport.Specifications
{
    [TestFixture]
    public class CloseAlbumMatchSpecificationFixture : CoreTest<CloseAlbumMatchSpecification>
    {
        private static Distance ZeroTrackDistance()
        {
            var distance = new Distance();
            distance.Add("track_title", 0.0);
            return distance;
        }

        // a download covering 10 of the monitored release's 14 tracks: the four missing-track
        // penalties alone push the full distance past the threshold
        private static LocalAlbumRelease GivenSubsetOfRelease(bool monitored, bool missingHaveFiles)
        {
            var localTracks = Builder<LocalTrack>.CreateListOfSize(10)
                .All()
                .With(x => x.Distance = ZeroTrackDistance())
                .Build()
                .ToList();

            var release = Builder<AlbumRelease>.CreateNew()
                .With(x => x.Monitored = monitored)
                .With(x => x.TrackCount = 14)
                .Build();

            var distance = new Distance();
            distance.Add("album", 0.0);
            distance.Add("artist", 0.0);

            var mapping = new TrackMapping
            {
                LocalExtra = new List<LocalTrack>(),
                MBExtra = Builder<Track>.CreateListOfSize(4).All().With(x => x.TrackFileId = missingHaveFiles ? 1 : 0).Build().ToList()
            };

            foreach (var localTrack in localTracks)
            {
                mapping.Mapping[localTrack] = Tuple.Create(Builder<Track>.CreateNew().Build(), ZeroTrackDistance());
            }

            foreach (var track in mapping.MBExtra)
            {
                distance.Add("missing_tracks", 1.0);
            }

            return new LocalAlbumRelease(localTracks)
            {
                AlbumRelease = release,
                TrackMapping = mapping,
                Distance = distance,
                NewDownload = true
            };
        }

        [Test]
        public void should_reject_subset_of_release_when_missing_tracks_have_no_files()
        {
            var item = GivenSubsetOfRelease(true, false);

            item.Distance.NormalizedDistance().Should().BeGreaterThan(ReleaseMatchTiering.AlbumThreshold);
            Subject.IsSatisfiedBy(item, null).Accepted.Should().BeFalse();
        }

        [Test]
        public void should_ignore_missing_tracks_that_existing_files_cover()
        {
            Subject.IsSatisfiedBy(GivenSubsetOfRelease(true, true), null).Accepted.Should().BeTrue();
        }

        [Test]
        public void should_not_ignore_missing_tracks_on_an_unmonitored_release()
        {
            Subject.IsSatisfiedBy(GivenSubsetOfRelease(false, true), null).Accepted.Should().BeFalse();
        }
    }
}
