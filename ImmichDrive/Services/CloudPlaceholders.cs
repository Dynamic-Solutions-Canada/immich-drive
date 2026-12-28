using System.Runtime.InteropServices;
using System.Text;
using static ImmichDrive.Classes.CloudFilter.CfApi;

namespace ImmichDrive.Services;

/// <summary>Creates the online-only files the drive is made of, through the Cloud Files API.</summary>
internal static class CloudPlaceholders
{
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;

    /// <summary>Creates a single dehydrated, in-sync file placeholder with the asset id as identity.</summary>
    public static void CreateFile(string baseDir, string fileName, string assetId, long size, DateTimeOffset createdAt)
    {
        // A zero-length cloud file can never request the original bytes during hydration.
        // Leave it unindexed so the next populate can retry metadata enrichment.
        if (size <= 0)
        {
            throw new InvalidOperationException($"Asset {assetId} has no usable file size");
        }

        IntPtr identity = IntPtr.Zero;
        try
        {
            byte[] idBytes = Encoding.UTF8.GetBytes(assetId);
            identity = Marshal.AllocHGlobal(idBytes.Length);
            Marshal.Copy(idBytes, 0, identity, idBytes.Length);

            long ft = createdAt.UtcDateTime.ToFileTimeUtc();
            var infos = new[]
            {
                new CF_PLACEHOLDER_CREATE_INFO
                {
                    RelativeFileName = fileName,
                    FsMetadata = new CF_FS_METADATA
                    {
                        BasicInfo = new FILE_BASIC_INFO
                        {
                            CreationTime = ft,
                            LastAccessTime = ft,
                            LastWriteTime = ft,
                            ChangeTime = ft,
                            FileAttributes = FILE_ATTRIBUTE_NORMAL,
                        },
                        FileSize = Math.Max(size, 0),
                    },
                    FileIdentity = identity,
                    FileIdentityLength = (uint)idBytes.Length,
                    Flags = CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC,
                },
            };

            int hr = CfCreatePlaceholders(baseDir, infos, 1, CF_CREATE_FLAGS.CF_CREATE_FLAG_NONE, out _);
            if (hr < 0 && hr != unchecked((int)0x800700B7)) // ignore "already exists"
            {
                throw new COMException($"CfCreatePlaceholders failed for {fileName}", hr);
            }
        }
        finally
        {
            if (identity != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(identity);
            }
        }
    }
}
