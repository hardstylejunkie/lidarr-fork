using System.Collections.Generic;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Music;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.CustomFormats
{
    [TestFixture]
    public class CustomFormatCalculationServiceFixture : CoreTest<CustomFormatCalculationService>
    {
        private Artist _artist;

        [SetUp]
        public void Setup()
        {
            _artist = new Artist { Name = "2Pac" };
        }

        private void GivenFormats(params CustomFormat[] formats)
        {
            Mocker.GetMock<ICustomFormatService>()
                  .Setup(s => s.All())
                  .Returns(new List<CustomFormat>(formats));
        }

        private static TrackFile DiskScannedFile(string path)
        {
            return new TrackFile
            {
                Path = path,
                Quality = new QualityModel(Quality.FLAC)
            };
        }

        [TestCase("01-Linkin_Park-In_The_End.flac")]
        [TestCase("01-Artist-Intro.flac")]
        public void should_not_take_a_word_of_the_track_name_for_a_release_group(string name)
        {
            var format = new CustomFormat("Has Release Group", new ReleaseGroupSpecification { Value = @".+" });
            GivenFormats(format);
            var f = DiskScannedFile("/music/Artist/Artist - Album (2000) [WEB][FLAC]-NoRlsGroup/01 - Intro.flac");
            f.OriginalFilePath = name;
            Subject.ParseCustomFormat(f, _artist).Should().BeEmpty();
        }

        [Test]
        public void should_parse_release_group_from_album_folder_when_scene_name_is_missing()
        {
            var format = new CustomFormat("Has Release Group", new ReleaseGroupSpecification { Value = @".+" });
            GivenFormats(format);

            var trackFile = DiskScannedFile("/data/media/music/2Pac/2Pac - Ghetto Gospel_ The Birth of a Legend (2012) [CD][FLAC]-WRE/01 - 2Pac - Ghetto Gospel_ The Birth of a Legend - Soulja's Revenge.flac");

            Subject.ParseCustomFormat(trackFile, _artist).Should().BeEquivalentTo(new List<CustomFormat> { format });
        }

        [Test]
        public void should_match_release_title_format_against_album_folder_when_scene_name_is_missing()
        {
            var format = new CustomFormat("CD", new ReleaseTitleSpecification { Value = @"\[CD\]" });
            GivenFormats(format);

            var trackFile = DiskScannedFile("/data/media/music/2Pac/2Pac - Ghetto Gospel_ The Birth of a Legend (2012) [CD][FLAC]-WRE/01 - 2Pac - Ghetto Gospel_ The Birth of a Legend - Soulja's Revenge.flac");

            Subject.ParseCustomFormat(trackFile, _artist).Should().BeEquivalentTo(new List<CustomFormat> { format });
        }

        [Test]
        public void should_walk_past_disc_folder_to_album_folder()
        {
            var format = new CustomFormat("Has Release Group", new ReleaseGroupSpecification { Value = @"^WRE$" });
            GivenFormats(format);

            var trackFile = DiskScannedFile("/data/media/music/2Pac/2Pac - Greatest Hits (1998) [CD][FLAC]-WRE/CD1/01 - 2Pac - Greatest Hits - Keep Ya Head Up.flac");

            Subject.ParseCustomFormat(trackFile, _artist).Should().BeEquivalentTo(new List<CustomFormat> { format });
        }

        [Test]
        public void should_not_match_release_group_when_no_folder_or_file_carries_one()
        {
            var format = new CustomFormat("Has Release Group", new ReleaseGroupSpecification { Value = @".+" });
            GivenFormats(format);

            var trackFile = DiskScannedFile("/data/media/music/2Pac/Loose Tracks/01 - 2Pac - Changes.flac");

            Subject.ParseCustomFormat(trackFile, _artist).Should().BeEmpty();
        }

        [Test]
        public void should_prefer_scene_name_over_folder_name()
        {
            var format = new CustomFormat("WEB", new ReleaseTitleSpecification { Value = @"\bWEB\b" });
            GivenFormats(format);

            var trackFile = DiskScannedFile("/data/media/music/2Pac/2Pac - Ghetto Gospel_ The Birth of a Legend (2012) [CD][FLAC]-WRE/01 - Soulja's Revenge.flac");
            trackFile.SceneName = "2Pac-Ghetto_Gospel-WEB-2012-GRP";

            Subject.ParseCustomFormat(trackFile, _artist).Should().BeEquivalentTo(new List<CustomFormat> { format });
        }

        [Test]
        public void should_keep_stored_release_group_when_present()
        {
            var format = new CustomFormat("Stored Group", new ReleaseGroupSpecification { Value = @"^STORED$" });
            GivenFormats(format);

            var trackFile = DiskScannedFile("/data/media/music/2Pac/2Pac - Ghetto Gospel_ The Birth of a Legend (2012) [CD][FLAC]-WRE/01 - Soulja's Revenge.flac");
            trackFile.ReleaseGroup = "STORED";

            Subject.ParseCustomFormat(trackFile, _artist).Should().BeEquivalentTo(new List<CustomFormat> { format });
        }

        [Test]
        public void should_treat_norlsgroup_folder_placeholder_as_no_release_group()
        {
            var format = new CustomFormat("Has Release Group", new ReleaseGroupSpecification { Value = @".+" });
            GivenFormats(format);

            var trackFile = DiskScannedFile("/data/media/music/Kenny Chesney/Kenny Chesney - I Will Stand (1997) [CD][FLAC]-NoRlsGroup/01 - Kenny Chesney - I Will Stand - From Hillbilly Heaven to Honky Tonk Hell.flac");

            Subject.ParseCustomFormat(trackFile, _artist).Should().BeEmpty();
        }

        [Test]
        public void should_treat_stored_norlsgroup_placeholder_as_no_release_group()
        {
            var format = new CustomFormat("Has Release Group", new ReleaseGroupSpecification { Value = @".+" });
            GivenFormats(format);

            var trackFile = DiskScannedFile("/data/media/music/2Pac/Loose Tracks/01 - 2Pac - Changes.flac");
            trackFile.ReleaseGroup = "NoRlsGroup";

            Subject.ParseCustomFormat(trackFile, _artist).Should().BeEmpty();
        }
    }
}
