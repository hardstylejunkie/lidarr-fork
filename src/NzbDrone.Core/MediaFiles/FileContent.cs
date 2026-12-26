using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace NzbDrone.Core.MediaFiles
{
    public static class FileContent
    {
        // False as well when one of them can't be read: the caller then keeps both
        public static bool IsSame(string left, string right)
        {
            try
            {
                using var leftStream = File.OpenRead(left);
                using var rightStream = File.OpenRead(right);

                return leftStream.Length == rightStream.Length && SHA256.HashData(leftStream).SequenceEqual(SHA256.HashData(rightStream));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
