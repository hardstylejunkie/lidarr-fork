using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FizzWare.NBuilder;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.MediaFiles.TrackImport.Identification;
using NzbDrone.Core.MediaFiles.TrackImport.Specifications;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.MediaFiles.TrackImport.Specifications
{
    [TestFixture]
    public class NoMissingOrUnmatchedTracksSpecificationFixture : CoreTest<NoMissingOrUnmatchedTracksSpecification>
    {
        private static LocalAlbumRelease Given(int files, int unmatched, int missing, bool monitored, bool missingHaveFiles, bool newDownload = true)
        {
            var localTracks = Builder<LocalTrack>.CreateListOfSize(files)
                .All()
                .With(x => x.Path = Path.Combine(@"C:\music\incoming\album".AsOsAgnostic(), x.Path + ".flac"))
                .Build()
                .ToList();

            var release = Builder<AlbumRelease>.CreateNew()
                .With(x => x.Monitored = monitored)
                .With(x => x.TrackCount = files - unmatched + missing)
                .Build();

            var mapping = new TrackMapping
            {
                LocalExtra = localTracks.Skip(files - unmatched).ToList(),
                MBExtra = missing == 0
                    ? new List<Track>()
                    : Builder<Track>.CreateListOfSize(missing).All().With(x => x.TrackFileId = missingHaveFiles ? 1 : 0).Build().ToList()
            };

            foreach (var localTrack in localTracks.Take(files - unmatched))
            {
                mapping.Mapping[localTrack] = Tuple.Create(Builder<Track>.CreateNew().Build(), new Distance());
            }

            return new LocalAlbumRelease(localTracks)
            {
                AlbumRelease = release,
                TrackMapping = mapping,
                NewDownload = newDownload
            };
        }

        [Test]
        public void should_accept_complete_release()
        {
            Subject.IsSatisfiedBy(Given(12, 0, 0, true, false), null).Accepted.Should().BeTrue();
        }

        [Test]
        public void should_accept_existing_files_whatever_the_mapping()
        {
            Subject.IsSatisfiedBy(Given(12, 3, 3, false, false, newDownload: false), null).Accepted.Should().BeTrue();
        }

        [Test]
        public void should_reject_more_unmatched_files_than_allowed()
        {
            var decision = Subject.IsSatisfiedBy(Given(12, 2, 0, true, false), null);

            decision.Accepted.Should().BeFalse();
            decision.Reason.Should().Be("Has unmatched tracks");
        }

        [Test]
        public void should_reject_any_unmatched_file_in_a_small_download()
        {
            Subject.IsSatisfiedBy(Given(2, 1, 0, true, false), null).Accepted.Should().BeFalse();
        }

        [Test]
        public void should_accept_one_unmatched_file_in_twelve()
        {
            Subject.IsSatisfiedBy(Given(12, 1, 0, true, false), null).Accepted.Should().BeTrue();
        }

        [Test]
        public void should_reject_missing_tracks_without_files()
        {
            var decision = Subject.IsSatisfiedBy(Given(14, 0, 2, true, false), null);

            decision.Accepted.Should().BeFalse();
            decision.Reason.Should().Be("Has missing tracks");
        }

        [Test]
        public void should_accept_missing_tracks_that_already_have_files_on_the_monitored_release()
        {
            Subject.IsSatisfiedBy(Given(14, 0, 2, true, true), null).Accepted.Should().BeTrue();
        }

        [Test]
        public void should_reject_missing_tracks_with_files_on_an_unmonitored_release()
        {
            Subject.IsSatisfiedBy(Given(14, 0, 2, false, true), null).Accepted.Should().BeFalse();
        }
    }
}
