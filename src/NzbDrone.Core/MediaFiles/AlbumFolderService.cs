using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NzbDrone.Common;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Music;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.MediaFiles
{
    // Homelab fork (2026-12-12): one album, one folder.
    // The album-folder part of the track format may carry per-FILE tokens ({Quality Depth}, {Release Group}, ...), so an
    // album filled from more than one download (a per-track fill, a per-track upgrade, a file adopted from disk) got one
    // folder per quality/group, and Plex shows one album per folder (191 of 16,261 albums on the homelab box). Now:
    // - an import joins the folder holding the album's other files (the ones this import does not replace), in the same
    //   layout (flat, or disc subfolders); a full-album upgrade replaces everything, so it still gets a folder of its own
    // - an import without such files (a new album, a full upgrade) that would be spread over several folders goes into the
    //   one most of its files would get
    // - a rename gathers an album's files in the folder most of them would get on their own
    public class AlbumFolder
    {
        // first path segment below the artist folder
        public string Name { get; set; }

        // every file sits directly in it (no disc subfolders), so new files go there flat too
        public bool Flat { get; set; }
    }

    public interface IAlbumFolderService
    {
        AlbumFolder GetKeptFolder(Artist artist, int albumId, ICollection<int> replacedTrackIds);
        AlbumFolder GetNewFolder(List<LocalTrack> localTracks);
        AlbumFolder GetRenameFolder(Artist artist, Album album);
    }

    public class AlbumFolderService : IAlbumFolderService
    {
        private static readonly Regex DiscFolderRegex = new Regex(@"^(?:cd|dis[ck]|digital media|vinyl|side)[\W_]*\d{1,2}(?![0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly IMediaFileService _mediaFileService;
        private readonly IBuildFileNames _buildFileNames;

        public AlbumFolderService(IMediaFileService mediaFileService, IBuildFileNames buildFileNames)
        {
            _mediaFileService = mediaFileService;
            _buildFileNames = buildFileNames;
        }

        public AlbumFolder GetKeptFolder(Artist artist, int albumId, ICollection<int> replacedTrackIds)
        {
            if (artist?.Path == null || albumId <= 0)
            {
                return null;
            }

            // linked files of the monitored release only (GetFilesByAlbum), minus the ones this import replaces
            var kept = _mediaFileService.GetFilesByAlbum(albumId)
                .Where(f => !f.Tracks.Value.Any(t => replacedTrackIds.Contains(t.Id)))
                .Select(f => f.Path);

            var folder = PickFolder(artist.Path, kept);

            if (folder == null)
            {
                return null;
            }

            return IsShared(artist, folder, albumId) ? null : folder;
        }

        // a legacy folder shared with other albums ("07.Singles") is no home for a new file
        private bool IsShared(Artist artist, AlbumFolder folder, int albumId)
        {
            var files = _mediaFileService.GetFilesWithBasePath(Path.Combine(artist.Path, folder.Name));

            return files != null && files.Any(f => f.AlbumId > 0 && f.AlbumId != albumId);
        }

        private string BuildPath(Artist artist, LocalTrack localTrack)
        {
            if (localTrack.Tracks.Empty() || localTrack.Album == null)
            {
                return null;
            }

            foreach (var track in localTrack.Tracks.Where(x => x.AlbumRelease == null))
            {
                track.AlbumRelease = localTrack.Release;
            }

            var trackFile = new TrackFile
            {
                Path = localTrack.Path,
                SceneName = localTrack.SceneName,
                ReleaseGroup = localTrack.ReleaseGroup,
                Quality = localTrack.Quality,
                MediaInfo = localTrack.FileTrackInfo?.MediaInfo,
                AlbumId = localTrack.Album.Id,
                Tracks = localTrack.Tracks
            };

            return _buildFileNames.BuildTrackFilePath(localTrack.Tracks, artist, localTrack.Album, trackFile, Path.GetExtension(localTrack.Path));
        }

        private static string TopFolder(Artist artist, string path)
        {
            return artist.Path.IsParentPath(path) ? Split(artist.Path.GetRelativePath(path)).First() : null;
        }

        // The incoming files of one album. Null when they agree on a folder, or when putting them together would give two of
        // them the same path: then each keeps the one the naming format gives it.
        public AlbumFolder GetNewFolder(List<LocalTrack> localTracks)
        {
            var artist = localTracks.FirstOrDefault()?.Artist;

            if (artist?.Path == null || localTracks.Count < 2)
            {
                return null;
            }

            var paths = localTracks.Select(x => BuildPath(artist, x)).ToList();

            if (paths.Any(x => x == null) || paths.Select(x => TopFolder(artist, x)).Distinct().Count() < 2)
            {
                return null;
            }

            var picked = PickFolder(artist.Path, paths);

            if (picked == null || IsShared(artist, picked, localTracks.First().Album.Id))
            {
                return null;
            }

            var folder = new AlbumFolder { Name = picked.Name, Flat = false };
            var together = paths.Select(x => Apply(artist, x, folder)).ToList();

            return together.Distinct(PathEqualityComparer.Instance).Count() == together.Count ? folder : null;
        }

        public AlbumFolder GetRenameFolder(Artist artist, Album album)
        {
            if (artist?.Path == null || album == null)
            {
                return null;
            }

            var named = _mediaFileService.GetFilesByAlbum(album.Id)
                .Where(f => f.Tracks.Value.Any())
                .Select(f => _buildFileNames.BuildTrackFilePath(f.Tracks.Value, artist, album, f, Path.GetExtension(f.Path)));

            var folder = PickFolder(artist.Path, named);

            // the files keep the naming format's own layout below the album folder
            return folder == null ? null : new AlbumFolder { Name = folder.Name, Flat = false };
        }

        // pure (and static, so a mocked service never turns a path into null): move the path into the album folder
        public static string Apply(Artist artist, string trackFilePath, AlbumFolder albumFolder)
        {
            if (albumFolder == null || artist?.Path == null || trackFilePath == null || !artist.Path.IsParentPath(trackFilePath))
            {
                return trackFilePath;
            }

            var segments = Split(artist.Path.GetRelativePath(trackFilePath));

            // the track format has no album folder: nothing to keep together
            if (segments.Length < 2)
            {
                return trackFilePath;
            }

            var rest = albumFolder.Flat ? new[] { segments.Last() } : segments.Skip(1);

            return Path.Combine(new[] { artist.Path, albumFolder.Name }.Concat(rest).ToArray());
        }

        public static AlbumFolder PickFolder(string artistPath, IEnumerable<string> trackFilePaths)
        {
            var best = trackFilePaths
                .Where(p => p != null && artistPath.IsParentPath(p))
                .Select(p => Split(artistPath.GetRelativePath(p)))
                .Where(s => s.Length >= 2)
                .GroupBy(s => s[0], StringComparer.Ordinal)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .FirstOrDefault();

            return best == null ? null : new AlbumFolder { Name = best.Key, Flat = best.All(s => s.Length == 2) };
        }

        // "CD1", "Disc 02": one disc of a release, the folder above it is the release
        public static bool IsDiscFolder(string folderName)
        {
            return folderName != null && DiscFolderRegex.IsMatch(folderName);
        }

        private static string[] Split(string relativePath)
        {
            return relativePath.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        }
    }
}
