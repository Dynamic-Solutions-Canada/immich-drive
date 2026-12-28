using System.IO;

namespace ImmichDrive.Services;

/// <summary>
/// Explorer's "Always keep on this device" and "Free up space" marks, which .NET has no names for.
/// </summary>
internal static class PinState
{
    /// <summary>FILE_ATTRIBUTE_PINNED: "Always keep on this device".</summary>
    public const FileAttributes Pinned = (FileAttributes)0x00080000;

    /// <summary>FILE_ATTRIBUTE_UNPINNED: "Free up space".</summary>
    public const FileAttributes Unpinned = (FileAttributes)0x00100000;

    /// <summary>
    /// True when the item is pinned, or inherits it from the nearest marked folder above it, up to and
    /// including <paramref name="root"/>. Throws when a folder on the way can't be read.
    /// </summary>
    public static bool IsPinned(string root, string path, FileAttributes attributes)
    {
        if ((attributes & Unpinned) != 0)
        {
            return false;
        }

        if ((attributes & Pinned) != 0)
        {
            return true;
        }

        for (string? parent = Path.GetDirectoryName(path);
             parent != null && parent.StartsWith(root, StringComparison.OrdinalIgnoreCase);
             parent = Path.GetDirectoryName(parent))
        {
            FileAttributes parentAttributes = File.GetAttributes(parent);
            if ((parentAttributes & Unpinned) != 0)
            {
                return false;
            }

            if ((parentAttributes & Pinned) != 0)
            {
                return true;
            }

            if (parent.Equals(root, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
        }
        return false;
    }
}
