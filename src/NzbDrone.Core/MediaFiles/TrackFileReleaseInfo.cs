using System.IO;
using NzbDrone.Common.Extensions;

namespace NzbDrone.Core.MediaFiles
{
    public static class TrackFileReleaseInfo
    {
        // Track file names rarely carry release information (source, format, group) —
        // the album/release folder does. Prefer the closest ancestor folder that
        // parses as an album release so files without a stored scene name (e.g.
        // library imports from disk) still expose their release details.
        public static string ResolveReleaseTitle(TrackFile trackFile)
        {
            if (trackFile.SceneName.IsNotNullOrWhiteSpace())
            {
                return trackFile.SceneName;
            }

            var path = trackFile.OriginalFilePath.IsNotNullOrWhiteSpace() ? trackFile.OriginalFilePath : trackFile.Path;

            if (path.IsNullOrWhiteSpace())
            {
                return string.Empty;
            }

            var releaseTitle = Path.GetFileName(path);
            var parent = Path.GetDirectoryName(path);

            for (var i = 0; i < 2 && parent.IsNotNullOrWhiteSpace(); i++)
            {
                var folderName = Path.GetFileName(parent);

                if (folderName.IsNotNullOrWhiteSpace() && Parser.Parser.ParseAlbumTitle(folderName) != null)
                {
                    return folderName;
                }

                parent = Path.GetDirectoryName(parent);
            }

            return releaseTitle;
        }

        public static string ResolveReleaseGroup(TrackFile trackFile)
        {
            var releaseGroup = trackFile.ReleaseGroup.IsNotNullOrWhiteSpace()
                ? trackFile.ReleaseGroup
                : Parser.Parser.ParseReleaseGroup(ResolveReleaseTitle(trackFile));

            // Legacy library convention: a literal "NoRlsGroup" suffix documents that no
            // release group is known — treat it as absent so those files score No-RlsGroup
            // and stay eligible for upgrades.
            if ("NoRlsGroup".Equals(releaseGroup, System.StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return releaseGroup;
        }
    }
}
