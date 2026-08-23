using System;
using System.Collections.Generic;
using System.Linq;
using FizzWare.NBuilder;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.MediaFiles.TrackImport.Identification;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.MediaFiles.TrackImport.Identification
{
    [TestFixture]
    public class ReleaseMatchTieringFixture : CoreTest
    {
        private static Distance ZeroDistance()
        {
            var distance = new Distance();
            distance.Add("album", 0.0);
            distance.Add("artist", 0.0);
            return distance;
        }

        private static List<Track> GivenTracks(int count, bool withFiles)
        {
            if (count == 0)
            {
                return new List<Track>();
            }

            return Builder<Track>.CreateListOfSize(count)
                .All()
                .With(x => x.TrackFileId = withFiles ? 1 : 0)
                .Build()
                .ToList();
        }

        private static TrackMapping GivenMapping(int matched, int unmatched, List<Track> missing)
        {
            var localTracks = Builder<LocalTrack>.CreateListOfSize(matched + unmatched).Build().ToList();
            var mapping = new TrackMapping
            {
                LocalExtra = localTracks.Skip(matched).ToList(),
                MBExtra = missing
            };

            foreach (var localTrack in localTracks.Take(matched))
            {
                mapping.Mapping[localTrack] = Tuple.Create(Builder<Track>.CreateNew().Build(), ZeroDistance());
            }

            return mapping;
        }

        private static AlbumRelease GivenRelease(int trackCount, bool monitored)
        {
            return Builder<AlbumRelease>.CreateNew()
                .With(x => x.TrackCount = trackCount)
                .With(x => x.Monitored = monitored)
                .Build();
        }

        [TestCase(1, 0)]
        [TestCase(9, 0)]
        [TestCase(10, 1)]
        [TestCase(19, 1)]
        [TestCase(20, 2)]
        public void should_allow_one_unmatched_file_per_ten(int files, int allowed)
        {
            ReleaseMatchTiering.AllowedUnmatchedFiles(files).Should().Be(allowed);
        }

        [Test]
        public void complete_match_is_complete()
        {
            var mapping = GivenMapping(12, 0, new List<Track>());

            ReleaseMatchTiering.GetTier(12, mapping, ZeroDistance(), GivenRelease(12, false), 0).Should().Be(ReleaseMatchTier.Complete);
        }

        [Test]
        public void one_extra_file_in_twelve_is_still_complete()
        {
            var mapping = GivenMapping(11, 1, new List<Track>());

            ReleaseMatchTiering.GetTier(12, mapping, ZeroDistance(), GivenRelease(11, false), 0).Should().Be(ReleaseMatchTier.Complete);
        }

        [Test]
        public void two_extra_files_in_twelve_is_incomplete()
        {
            var mapping = GivenMapping(10, 2, new List<Track>());

            ReleaseMatchTiering.GetTier(12, mapping, ZeroDistance(), GivenRelease(10, false), 0).Should().Be(ReleaseMatchTier.Incomplete);
        }

        [Test]
        public void missing_track_without_a_file_is_incomplete()
        {
            var mapping = GivenMapping(12, 0, GivenTracks(1, false));

            ReleaseMatchTiering.GetTier(12, mapping, ZeroDistance(), GivenRelease(13, true), 12).Should().Be(ReleaseMatchTier.Incomplete);
        }

        [Test]
        public void missing_tracks_with_files_on_the_monitored_release_are_filled()
        {
            var mapping = GivenMapping(14, 0, GivenTracks(2, true));

            ReleaseMatchTiering.GetTier(14, mapping, ZeroDistance(), GivenRelease(16, true), 16).Should().Be(ReleaseMatchTier.FilledByExistingFiles);
        }

        [Test]
        public void missing_tracks_with_files_on_an_unmonitored_release_are_incomplete()
        {
            var mapping = GivenMapping(14, 0, GivenTracks(2, true));

            ReleaseMatchTiering.GetTier(14, mapping, ZeroDistance(), GivenRelease(16, false), 16).Should().Be(ReleaseMatchTier.Incomplete);
        }

        [Test]
        public void complete_smaller_release_than_files_on_disk_drops_tracks()
        {
            var mapping = GivenMapping(14, 0, new List<Track>());

            ReleaseMatchTiering.GetTier(14, mapping, ZeroDistance(), GivenRelease(14, false), 16).Should().Be(ReleaseMatchTier.DropsExistingTracks);
        }

        [Test]
        public void complete_release_with_more_tracks_than_on_disk_is_complete()
        {
            var mapping = GivenMapping(14, 0, new List<Track>());

            ReleaseMatchTiering.GetTier(14, mapping, ZeroDistance(), GivenRelease(14, false), 12).Should().Be(ReleaseMatchTier.Complete);
        }

        [Test]
        public void complete_match_on_the_monitored_release_is_complete_whatever_is_on_disk()
        {
            var mapping = GivenMapping(14, 0, new List<Track>());

            ReleaseMatchTiering.GetTier(14, mapping, ZeroDistance(), GivenRelease(14, true), 16).Should().Be(ReleaseMatchTier.Complete);
        }

        [Test]
        public void far_album_match_is_incomplete_even_when_every_track_maps()
        {
            var mapping = GivenMapping(12, 0, new List<Track>());
            var distance = new Distance();
            distance.Add("album", 1.0);

            ReleaseMatchTiering.GetTier(12, mapping, distance, GivenRelease(12, true), 0).Should().Be(ReleaseMatchTier.Incomplete);
        }

        [Test]
        public void bad_track_match_is_incomplete_even_when_every_track_maps()
        {
            var mapping = GivenMapping(12, 0, new List<Track>());
            var worst = new Distance();
            worst.Add("track_title", 1.0);
            mapping.Mapping[mapping.Mapping.Keys.First()] = Tuple.Create(Builder<Track>.CreateNew().Build(), worst);

            ReleaseMatchTiering.GetTier(12, mapping, ZeroDistance(), GivenRelease(12, true), 0).Should().Be(ReleaseMatchTier.Incomplete);
        }

        [Test]
        public void nothing_matched_is_incomplete()
        {
            var mapping = GivenMapping(0, 1, new List<Track>());

            ReleaseMatchTiering.GetTier(1, mapping, ZeroDistance(), GivenRelease(1, true), 0).Should().Be(ReleaseMatchTier.Incomplete);
        }

        [Test]
        public void better_tier_wins_regardless_of_distance()
        {
            ReleaseMatchTiering.IsBetter(ReleaseMatchTier.Complete, 0.15, ReleaseMatchTier.Incomplete, 0.02).Should().BeTrue();
            ReleaseMatchTiering.IsBetter(ReleaseMatchTier.FilledByExistingFiles, 0.15, ReleaseMatchTier.DropsExistingTracks, 0.0).Should().BeTrue();
            ReleaseMatchTiering.IsBetter(ReleaseMatchTier.Incomplete, 0.02, ReleaseMatchTier.Complete, 0.15).Should().BeFalse();
        }

        [Test]
        public void lower_distance_wins_within_a_tier()
        {
            ReleaseMatchTiering.IsBetter(ReleaseMatchTier.Complete, 0.05, ReleaseMatchTier.Complete, 0.10).Should().BeTrue();
            ReleaseMatchTiering.IsBetter(ReleaseMatchTier.Complete, 0.10, ReleaseMatchTier.Complete, 0.05).Should().BeFalse();
            ReleaseMatchTiering.IsBetter(ReleaseMatchTier.Complete, 0.05, ReleaseMatchTier.Complete, 0.05).Should().BeFalse();
        }
    }
}
