using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Parser
{
    public interface IParsingService
    {
        Artist GetArtist(string title);
        Artist GetArtistFromTag(string file);
        RemoteAlbum Map(ParsedAlbumInfo parsedAlbumInfo, SearchCriteriaBase searchCriteria = null);
        RemoteAlbum Map(ParsedAlbumInfo parsedAlbumInfo, int artistId, IEnumerable<int> albumIds);
        List<Album> GetAlbums(ParsedAlbumInfo parsedAlbumInfo, Artist artist, SearchCriteriaBase searchCriteria = null);

        bool NamesAnotherVersion(RemoteAlbum remoteAlbum);

        // Music stuff here
        Album GetLocalAlbum(string filename, Artist artist);
    }

    public class ParsingService : IParsingService
    {
        // Separators of a joined credit in a release name: "A feat. B", "A & B", "A, B", "A x B". The words only look at the
        // spaces around them, so that neighbours can share one: "Lil Nas X feat. B" offers "Lil Nas X" and "Lil Nas".
        private static readonly Regex JoinedCreditRegex = new Regex(@"[,;&+]|(?<=\s)(?:/|x|and|with|vs|versus|feat|featuring|ft|pres|presents|meets)(?=[\s.])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // A guest at the end of an album title: "Uptown Funk feat Bruno Mars", "Uptown Funk (feat Bruno Mars)"
        private static readonly Regex TitleGuestRegex = new Regex(@"\s*[(\[]?\s*\b(?:feat|featuring|ft)\b[\s.]+[^()\[\]]+[)\]]?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Words that name another recording. "Little Mix" is a name.
        private static readonly Regex VersionRegex = new Regex(@"(?<!\blittle )\b(?:\w*mix(?:es|ed)?|edits?|live|acoustic|instrumentals?|karaoke|versions?|bootleg|unplugged|demos?|dub|vip|rework(?:ed)?|remake|acapp?ella|cappella|extended(?! (?:edition|play)\b)|covers?|tribute|sessions?|stripped|orchestral|mashup|sped|slowed|reprise|commentary)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ... but these are the same recordings, on an edition of the same album
        private static readonly Regex EditionRegex = new Regex(@"\b(?:deluxe|expanded|complete|standard|special|platinum|explicit|clean|edited|album|single|original|international|japan(?:ese)?|digital|itunes|bonus tracks?|remaster(?:ed)?) (?:version|mix)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // What a release name may say besides artist and title: year, source, format, bit depth, scene words, country, catalog number
        private static readonly Regex ReleaseWordRegex = new Regex(@"^(?:(?:19|20)\d\d|\d{1,3}|\d{1,3}(?:bit|khz|kbps)|bit|khz|kbps|flac|mp3|alac|aac|ogg|wav|m4a|v[02]|cbr|vbr|lossless|hi|res|hires|web|webflac|webrip|dl|\d?cd[smrep]?|cdep|cdsingle|mcd|\d?lp|vinyl|vls|sacd|dvd|digital|media|ep|single|album|promo|retail|proper|repack|rerip|int|internal|dirfix|nfofix|explicit|us|uk|eu|de|fr|jp|nl|au|ca|es|it|se|no|dk|[a-z]*\d{3,}[a-z0-9]*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex WordSeparatorRegex = new Regex(@"[\s._\-()\[\]{}]+", RegexOptions.Compiled);

        private readonly IArtistService _artistService;
        private readonly IAlbumService _albumService;
        private readonly ITrackService _trackService;
        private readonly IMediaFileService _mediaFileService;
        private readonly Logger _logger;

        public ParsingService(ITrackService trackService,
                              IArtistService artistService,
                              IAlbumService albumService,
                              IMediaFileService mediaFileService,
                              Logger logger)
        {
            _albumService = albumService;
            _artistService = artistService;
            _trackService = trackService;
            _mediaFileService = mediaFileService;
            _logger = logger;
        }

        public Artist GetArtist(string title)
        {
            var parsedAlbumInfo = Parser.ParseAlbumTitle(title);

            if (parsedAlbumInfo != null && !parsedAlbumInfo.ArtistName.IsNullOrWhiteSpace())
            {
                title = parsedAlbumInfo.ArtistName;
            }

            var artistInfo = _artistService.FindByName(title);

            if (artistInfo == null)
            {
                _logger.Debug("Trying inexact artist match for {0}", title);
                artistInfo = _artistService.FindByNameInexact(title);
            }

            // This artist is used as given when files are imported, so the album has to confirm it. Without that the
            // caller falls back to what was grabbed.
            if (artistInfo == null && parsedAlbumInfo != null)
            {
                artistInfo = FindJoinedRelease(parsedAlbumInfo).Artist;
            }

            return artistInfo;
        }

        public Artist GetArtistFromTag(string file)
        {
            var parsedTrackInfo = Parser.ParseMusicPath(file);

            var artist = new Artist();

            if (parsedTrackInfo.ArtistMBId.IsNotNullOrWhiteSpace())
            {
                artist = _artistService.FindById(parsedTrackInfo.ArtistMBId);

                if (artist != null)
                {
                    return artist;
                }
            }

            if (parsedTrackInfo == null || parsedTrackInfo.ArtistTitle.IsNullOrWhiteSpace())
            {
                return null;
            }

            artist = _artistService.FindByName(parsedTrackInfo.ArtistTitle);

            if (artist == null)
            {
                _logger.Debug("Trying inexact artist match for {0}", parsedTrackInfo.ArtistTitle);
                artist = _artistService.FindByNameInexact(parsedTrackInfo.ArtistTitle);
            }

            return artist;
        }

        public RemoteAlbum Map(ParsedAlbumInfo parsedAlbumInfo, SearchCriteriaBase searchCriteria = null)
        {
            var remoteAlbum = new RemoteAlbum
            {
                ParsedAlbumInfo = parsedAlbumInfo,
            };

            var artist = GetArtist(parsedAlbumInfo, searchCriteria);

            if (artist != null)
            {
                remoteAlbum.Artist = artist;
                remoteAlbum.Albums = GetAlbums(parsedAlbumInfo, artist, searchCriteria);
            }

            // Also with a guest in the title when the album was only found by an inexact match: a search compares the titles
            if (artist == null || remoteAlbum.Albums.Empty() ||
                (TitleGuestRegex.IsMatch(parsedAlbumInfo.AlbumTitle ?? string.Empty) && !remoteAlbum.Albums.Any(x => HasExactTitle(x, parsedAlbumInfo.AlbumTitle))))
            {
                var joined = FindJoinedRelease(parsedAlbumInfo, artist, searchCriteria);

                if (joined.Album != null)
                {
                    _logger.Debug("Matched {0} to {1} - {2} by its first artist and exact title", parsedAlbumInfo, joined.Artist, joined.Album);

                    // The title that was matched: later checks and lookups have to see the same one.
                    // ReleaseTitle keeps the name of the release.
                    parsedAlbumInfo.AlbumTitle = joined.AlbumTitle;
                    remoteAlbum.Artist = joined.Artist;
                    remoteAlbum.Albums = new List<Album> { joined.Album };
                }
            }

            return remoteAlbum;
        }

        // For "A feat. B - Title" and "A - Title feat. B". Joint releases belong to their first artist. Finds the artist and the
        // album together or nothing at all, and then everything stays as it was. The name and the title have to be exact,
        // only one album may have that title, and every other word in the release name has to be explained: "(Extended)",
        // "Remastered" or "Live" name a release of their own, which is found by its full title or not at all.
        private (Artist Artist, Album Album, string AlbumTitle) FindJoinedRelease(ParsedAlbumInfo parsedAlbumInfo, Artist knownArtist = null, SearchCriteriaBase searchCriteria = null)
        {
            if (parsedAlbumInfo.Discography || parsedAlbumInfo.AlbumTitle.IsNullOrWhiteSpace() || parsedAlbumInfo.ArtistName.IsNullOrWhiteSpace())
            {
                return default;
            }

            var artist = knownArtist ?? FindLeadingArtist(parsedAlbumInfo.ArtistName, searchCriteria?.Artist);

            if (artist == null || (searchCriteria != null && artist.Id != searchCriteria.Artist.Id))
            {
                return default;
            }

            var addition = GetTitleAddition(parsedAlbumInfo);

            if (addition == null)
            {
                return default;
            }

            var titles = new List<string> { parsedAlbumInfo.AlbumTitle };
            var guest = TitleGuestRegex.Match(parsedAlbumInfo.AlbumTitle);

            if (guest.Success && guest.Index > 0 && !VersionRegex.IsMatch(guest.Value))
            {
                titles.Add(parsedAlbumInfo.AlbumTitle.Substring(0, guest.Index));
            }

            foreach (var title in titles.Select(x => $"{x} {addition}".Trim()))
            {
                var albums = _albumService.FindAllByTitle(artist.ArtistMetadataId, title);

                if (albums == null || albums.Empty())
                {
                    continue;
                }

                // The fullest title that exists decides. A search gets the requested album of that name. When none of them was
                // requested it gets what the release really is, and rejects it: with nothing found, the next step would cut
                // the name down to the requested title.
                if (searchCriteria != null)
                {
                    var requested = albums.Where(x => searchCriteria.Albums.Any(a => a.Id == x.Id)).ToList();

                    albums = requested.Any() ? requested : albums.Take(1).ToList();
                }

                return albums.Count == 1 ? (artist, albums[0], title) : default;
            }

            return default;
        }

        // Words after the title that a release name doesn't normally have: "Remixes", "Live", "Deluxe Edition". Empty when
        // everything is explained, null when the name doesn't start with artist and title and can't be judged.
        private static string GetTitleAddition(ParsedAlbumInfo parsedAlbumInfo)
        {
            var release = Normalize(parsedAlbumInfo.ReleaseTitle);
            var start = Normalize($"{parsedAlbumInfo.ArtistName} {parsedAlbumInfo.AlbumTitle}");

            if (!$"{release} ".StartsWithIgnoreCase($"{start} "))
            {
                return null;
            }

            var rest = WithoutReleaseGroup(release.Substring(start.Length), parsedAlbumInfo);

            return string.Join(" ", rest.Replace("Original Mix", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(x => !ReleaseWordRegex.IsMatch(x)));
        }

        // For a name that was read with the names of the searched artist and album: those are found anywhere in it, even inside
        // another word ("One" in the group "DRONE"). True when the title isn't there as such, or when what follows it names
        // another recording: a remix pack must not be taken for the single.
        public bool NamesAnotherVersion(RemoteAlbum remoteAlbum)
        {
            var parsedAlbumInfo = remoteAlbum?.ParsedAlbumInfo;

            if (parsedAlbumInfo?.ReleaseTitle == null || parsedAlbumInfo.Discography || remoteAlbum.Albums == null || remoteAlbum.Albums.Empty())
            {
                return false;
            }

            var release = WithoutReleaseGroup(Normalize(parsedAlbumInfo.ReleaseTitle), parsedAlbumInfo);
            var artist = Normalize(parsedAlbumInfo.ArtistName);
            var title = Normalize(parsedAlbumInfo.AlbumTitle);

            if (title.IsNullOrWhiteSpace())
            {
                return false;
            }

            // The first one after the artist: "Love (Live at Love Parade)" is not "Love"
            var index = IndexOfWords(release, title, release.StartsWithIgnoreCase(artist) ? artist.Length : 0);

            return index < 0 || VersionRegex.IsMatch(EditionRegex.Replace(release.Substring(index + title.Length), " "));
        }

        private static int IndexOfWords(string text, string words, int start)
        {
            for (var index = text.IndexOf(words, start, StringComparison.OrdinalIgnoreCase); index >= 0; index = text.IndexOf(words, index + 1, StringComparison.OrdinalIgnoreCase))
            {
                var end = index + words.Length;

                if ((index == 0 || !SameWord(text[index - 1], text[index])) && (end == text.Length || !SameWord(text[end - 1], text[end])))
                {
                    return index;
                }
            }

            return -1;
        }

        // Scripts written without spaces (from CJK on) have no words to be inside of
        private static bool SameWord(char left, char right)
        {
            return char.IsLetterOrDigit(left) && char.IsLetterOrDigit(right) && left < '\u2E80' && right < '\u2E80';
        }

        private static string WithoutReleaseGroup(string name, ParsedAlbumInfo parsedAlbumInfo)
        {
            var group = Normalize(parsedAlbumInfo.ReleaseGroup);

            if (group.IsNullOrWhiteSpace() || !$" {name}".EndsWithIgnoreCase($" {group}"))
            {
                return name;
            }

            var rest = name.Substring(0, name.Length - group.Length).TrimEnd();

            // "FLAC-2014-LiVE" ends with a group, "Title-Live" doesn't
            return VersionRegex.IsMatch(group) && !ReleaseWordRegex.IsMatch(rest.Split(' ').Last()) ? name : rest;
        }

        private static string Normalize(string name)
        {
            return WordSeparatorRegex.Replace(name ?? string.Empty, " ").Trim();
        }

        // The longest leading part of the credit that is a known name, so "Simon & Garfunkel feat. B" is never "Simon"
        private Artist FindLeadingArtist(string credit, Artist searchedArtist)
        {
            foreach (var separator in JoinedCreditRegex.Matches(credit).OrderByDescending(x => x.Index))
            {
                var name = credit.Substring(0, separator.Index).Trim();

                if (name.IsNullOrWhiteSpace())
                {
                    continue;
                }

                var artist = searchedArtist != null && searchedArtist.CleanName == name.CleanArtistName()
                    ? searchedArtist
                    : _artistService.FindByName(name);

                if (artist != null)
                {
                    return artist;
                }
            }

            return null;
        }

        private static bool HasExactTitle(Album album, string title)
        {
            var cleanTitle = title.CleanArtistName();

            return album.Title == title || (cleanTitle.IsNotNullOrWhiteSpace() && album.CleanTitle == cleanTitle);
        }

        public List<Album> GetAlbums(ParsedAlbumInfo parsedAlbumInfo, Artist artist, SearchCriteriaBase searchCriteria = null)
        {
            var albumTitle = parsedAlbumInfo.AlbumTitle;
            var result = new List<Album>();

            if (parsedAlbumInfo.AlbumTitle == null)
            {
                return new List<Album>();
            }

            Album albumInfo = null;

            if (parsedAlbumInfo.Discography)
            {
                if (parsedAlbumInfo.DiscographyStart > 0)
                {
                    return _albumService.ArtistAlbumsBetweenDates(artist,
                        new DateTime(parsedAlbumInfo.DiscographyStart, 1, 1),
                        new DateTime(parsedAlbumInfo.DiscographyEnd, 12, 31),
                        false);
                }

                if (parsedAlbumInfo.DiscographyEnd > 0)
                {
                    return _albumService.ArtistAlbumsBetweenDates(artist,
                        new DateTime(1800, 1, 1),
                        new DateTime(parsedAlbumInfo.DiscographyEnd, 12, 31),
                        false);
                }

                return _albumService.GetAlbumsByArtist(artist.Id);
            }

            if (searchCriteria != null)
            {
                var cleanAlbumTitle = albumTitle.CleanArtistName();
                albumInfo = searchCriteria.Albums.ExclusiveOrDefault(e => e.Title == albumTitle || e.CleanTitle == cleanAlbumTitle);
            }

            if (albumInfo == null)
            {
                albumInfo = DisambiguateAlbums(_albumService.FindAllByTitle(artist.ArtistMetadataId, parsedAlbumInfo.AlbumTitle), parsedAlbumInfo);
            }

            if (albumInfo == null)
            {
                _logger.Debug("Trying inexact album match for {0}", parsedAlbumInfo.AlbumTitle);
                albumInfo = _albumService.FindByTitleInexact(artist.ArtistMetadataId, parsedAlbumInfo.AlbumTitle);
            }

            if (albumInfo != null)
            {
                result.Add(albumInfo);
            }
            else
            {
                _logger.Debug("Unable to find {0}", parsedAlbumInfo);
            }

            return result;
        }

        public RemoteAlbum Map(ParsedAlbumInfo parsedAlbumInfo, int artistId, IEnumerable<int> albumIds)
        {
            return new RemoteAlbum
            {
                ParsedAlbumInfo = parsedAlbumInfo,
                Artist = _artistService.GetArtist(artistId),
                Albums = _albumService.GetAlbums(albumIds)
            };
        }

        private Album DisambiguateAlbums(List<Album> candidates, ParsedAlbumInfo parsedAlbumInfo)
        {
            if (candidates == null || candidates.Count == 0)
            {
                return null;
            }

            if (candidates.Count == 1)
            {
                return candidates[0];
            }

            // Multiple albums share the same title, most commonly an album and its
            // identically-named lead single. A full-album release is far more likely
            // to be the more substantial type, so prefer Album > EP > Single.
            var ordered = candidates.OrderBy(a => GetAlbumTypePriority(a.AlbumType)).ToList();

            if (GetAlbumTypePriority(ordered[0].AlbumType) < GetAlbumTypePriority(ordered[1].AlbumType))
            {
                _logger.Debug("Multiple albums titled '{0}' found, mapping to {1} '{0}'", parsedAlbumInfo.AlbumTitle, ordered[0].AlbumType);
                return ordered[0];
            }

            _logger.Debug("Multiple albums titled '{0}' with the same type, unable to disambiguate", parsedAlbumInfo.AlbumTitle);
            return null;
        }

        private static int GetAlbumTypePriority(string albumType)
        {
            switch (albumType?.ToLowerInvariant())
            {
                case "album":
                    return 0;
                case "ep":
                    return 1;
                case "single":
                    return 2;
                case "broadcast":
                    return 3;
                default:
                    return 4;
            }
        }

        private Artist GetArtist(ParsedAlbumInfo parsedAlbumInfo, SearchCriteriaBase searchCriteria)
        {
            Artist artist = null;

            if (searchCriteria != null)
            {
                if (searchCriteria.Artist.CleanName == parsedAlbumInfo.ArtistName.CleanArtistName())
                {
                    return searchCriteria.Artist;
                }
            }

            artist = _artistService.FindByName(parsedAlbumInfo.ArtistName);

            if (artist == null)
            {
                _logger.Debug("Trying inexact artist match for {0}", parsedAlbumInfo.ArtistName);
                artist = _artistService.FindByNameInexact(parsedAlbumInfo.ArtistName);
            }

            if (artist == null)
            {
                _logger.Debug("No matching artist {0}", parsedAlbumInfo.ArtistName);
                return null;
            }

            return artist;
        }

        public Album GetLocalAlbum(string filename, Artist artist)
        {
            if (Path.HasExtension(filename))
            {
                filename = Path.GetDirectoryName(filename);
            }

            var tracksInAlbum = _mediaFileService.GetFilesByArtist(artist.Id)
                .FindAll(s => Path.GetDirectoryName(s.Path) == filename)
                .DistinctBy(s => s.AlbumId)
                .ToList();

            return tracksInAlbum.Count == 1 ? _albumService.GetAlbum(tracksInAlbum.First().AlbumId) : null;
        }
    }
}
