using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NLog;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Extensions;

namespace NzbDrone.Core.MediaFiles
{
    // Homelab fork (2026-12-25): every file that moves while one album is imported, so all of it can be undone until the
    // database has accepted the import.
    // The files it replaces are set aside first: renamed into a hidden folder next to them. That is quick, stays on the same
    // disk and frees their names. Library scans skip hidden folders. If Lidarr is killed in between, the files are still there.
    public class AlbumImportFiles
    {
        private readonly IDiskProvider _diskProvider;
        private readonly IRecycleBinProvider _recycleBinProvider;
        private readonly Logger _logger;
        private readonly string _id = Guid.NewGuid().ToString("N");

        // where each replaced file is meanwhile, null when it wasn't on disk to begin with
        private readonly List<(TrackFile File, string Aside)> _replaced = new List<(TrackFile, string)>();
        private readonly List<Incoming> _incoming = new List<Incoming>();

        public AlbumImportFiles(IDiskProvider diskProvider, IRecycleBinProvider recycleBinProvider, Logger logger)
        {
            _diskProvider = diskProvider;
            _recycleBinProvider = recycleBinProvider;
            _logger = logger;
        }

        public void SetAside(TrackFile trackFile)
        {
            if (!_diskProvider.FileExists(trackFile.Path))
            {
                _logger.Debug("Existing track file missing from disk: {0}", trackFile.Path);
                _replaced.Add((trackFile, null));

                return;
            }

            var aside = Path.Combine(Path.GetDirectoryName(trackFile.Path), $".replaced-{_id}", Path.GetFileName(trackFile.Path));

            _logger.Debug("Setting aside existing track file: {0}", trackFile);
            MoveInto(trackFile.Path, aside);
            _replaced.Add((trackFile, aside));
        }

        // Before the transfer. The path of the track file changes once that has happened.
        public void AddIncoming(TrackFile trackFile, bool copyOnly)
        {
            _incoming.Add(new Incoming
            {
                TrackFile = trackFile,
                Source = trackFile.Path,
                CopyOnly = copyOnly,
                Size = _diskProvider.GetFileSize(trackFile.Path),
                Modified = _diskProvider.FileGetLastWrite(trackFile.Path)
            });
        }

        // One new file back to the download, if it got as far as the library. Never throws. Returns where it is when that is
        // not where it came from.
        public List<string> TakeBack(TrackFile trackFile, string artistPath)
        {
            var notes = new List<string>();

            foreach (var incoming in _incoming.Where(x => x.TrackFile == trackFile && !trackFile.Path.PathEquals(x.Source)))
            {
                try
                {
                    TakeBack(incoming, notes);
                    RemoveEmptyFolders(Path.GetDirectoryName(trackFile.Path), artistPath);
                }
                catch (Exception e)
                {
                    _logger.Error(e, "Couldn't take back {0}", trackFile.Path);
                    notes.Add($"new file still at {trackFile.Path}");
                }
            }

            _incoming.RemoveAll(x => x.TrackFile == trackFile);

            return notes;
        }

        // Everything back where it was. Never throws, it runs while another failure is being handled. Restored: every replaced
        // file has its old path again. Notes: files that ended up somewhere else.
        public (bool Restored, List<string> Notes) PutBack(string artistPath)
        {
            var restored = true;
            var notes = new List<string>();

            foreach (var incoming in _incoming.ToList())
            {
                notes.AddRange(TakeBack(incoming.TrackFile, artistPath));
            }

            foreach (var (file, aside) in _replaced.Where(x => x.Aside != null))
            {
                try
                {
                    // refuses when something else has that name
                    _diskProvider.MoveFile(aside, file.Path);
                    RemoveIfEmpty(Path.GetDirectoryName(aside));
                }
                catch (Exception e)
                {
                    _logger.Error(e, "Couldn't put {0} back, it is still at {1}", file.Path, aside);
                    notes.Add($"old file at {aside}");
                    restored = false;
                }
            }

            return (restored, notes);
        }

        // The import is in the database. The new files stay whatever happens to the old ones.
        public void RecycleReplaced(string rootFolder)
        {
            foreach (var (file, aside) in _replaced.Where(x => x.Aside != null))
            {
                try
                {
                    var folder = Path.GetDirectoryName(file.Path);
                    var subfolder = rootFolder.IsNotNullOrWhiteSpace() && rootFolder.IsParentPath(folder) ? rootFolder.GetRelativePath(folder) : string.Empty;

                    _recycleBinProvider.DeleteFile(aside, subfolder);
                    RemoveIfEmpty(Path.GetDirectoryName(aside));
                }
                catch (Exception e)
                {
                    _logger.Error(e, "Couldn't move the replaced file {0} to the recycle bin, it is still at {1}", file.Path, aside);
                }
            }
        }

        // The transferred file may be the only copy: it is only deleted when the download provably still has it
        private void TakeBack(Incoming incoming, List<string> notes)
        {
            var path = incoming.TrackFile.Path;

            if (!_diskProvider.FileExists(path))
            {
                return;
            }

            if (incoming.CopyOnly && IsStillInDownload(incoming))
            {
                _diskProvider.DeleteFile(path);
                return;
            }

            var target = GetFreePath(incoming.Source);

            try
            {
                MoveInto(path, target);
            }
            catch (Exception e)
            {
                // out of the way of the old file at least
                target = Path.Combine(Path.GetDirectoryName(path), $".not-imported-{_id}", Path.GetFileName(path));
                _logger.Error(e, "Couldn't move {0} back to the download, keeping it at {1}", path, target);
                MoveInto(path, target);
            }

            if (!target.PathEquals(incoming.Source))
            {
                _logger.Warn("{0} was taken, the file that came from there is now at {1}", incoming.Source, target);
                notes.Add($"new file at {target}");
            }
        }

        private bool IsStillInDownload(Incoming incoming)
        {
            if (!_diskProvider.FileExists(incoming.Source))
            {
                return false;
            }

            // untouched since the transfer, or a hardlink of the file whose tags were written meanwhile
            return (_diskProvider.GetFileSize(incoming.Source) == incoming.Size && _diskProvider.FileGetLastWrite(incoming.Source) == incoming.Modified) ||
                   FileContent.IsSame(incoming.Source, incoming.TrackFile.Path);
        }

        private string GetFreePath(string path)
        {
            var free = path;

            for (var i = 2; _diskProvider.FileExists(free); i++)
            {
                free = Path.Combine(Path.GetDirectoryName(path), $"{Path.GetFileNameWithoutExtension(path)} ({i}){Path.GetExtension(path)}");
            }

            return free;
        }

        private void MoveInto(string source, string destination)
        {
            var folder = Path.GetDirectoryName(destination);

            _diskProvider.CreateFolder(folder);

            try
            {
                _diskProvider.MoveFile(source, destination);
            }
            catch
            {
                RemoveIfEmpty(folder);
                throw;
            }
        }

        // folders that were made for the new files
        private void RemoveEmptyFolders(string folder, string artistPath)
        {
            while (artistPath.IsParentPath(folder) && RemoveIfEmpty(folder))
            {
                folder = Path.GetDirectoryName(folder);
            }
        }

        private bool RemoveIfEmpty(string folder)
        {
            if (!_diskProvider.FolderExists(folder) || !_diskProvider.FolderEmpty(folder))
            {
                return false;
            }

            _diskProvider.DeleteFolder(folder, false);

            return true;
        }

        private class Incoming
        {
            public TrackFile TrackFile { get; set; }
            public string Source { get; set; }
            public bool CopyOnly { get; set; }
            public long Size { get; set; }
            public DateTime Modified { get; set; }
        }
    }
}
