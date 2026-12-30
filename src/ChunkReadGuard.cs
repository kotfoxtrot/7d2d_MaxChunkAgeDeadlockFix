using System;
using System.IO;
using System.Threading;
using HarmonyLib;
using Noemax.GZip;

namespace MaxChunkAgeDeadlockFix
{
    internal sealed class ChunkReadContext
    {
        private const int RawCapacity = 512000;

        private const int PlainCapacity = 65536;

        private const int HeaderLength = 8;

        [ThreadStatic]
        private static ChunkReadContext current;

        private readonly MemoryStream raw = new MemoryStream(RawCapacity);

        private readonly MemoryStream plain = new MemoryStream(PlainCapacity);

        private readonly PooledBinaryReader reader = new PooledBinaryReader();

        private readonly byte[] buffer = new byte[4096];

        private DeflateInputStream inflater;

        internal int Depth;

        internal static ChunkReadContext Current
        {
            get
            {
                if (current == null)
                {
                    current = new ChunkReadContext();
                }

                return current;
            }
        }

        private ChunkReadContext()
        {
            reader.SetBaseStream(plain);
        }

        internal PooledBinaryReader Read(RegionFileAccessMultipleChunks access, string dir, int chunkX, int chunkZ, string ext, out uint version)
        {
            version = 0u;
            raw.SetLength(0L);
            plain.SetLength(0L);

            access.GetRegionCoords(chunkX, chunkZ, out int regionX, out int regionZ);
            RegionFile region = access.GetRFC(regionX, regionZ, dir, ext);
            lock (region)
            {
                if (!region.HasChunk(chunkX, chunkZ))
                {
                    return null;
                }

                region.ReadData(chunkX, chunkZ, raw);
            }

            byte[] head = raw.GetBuffer();
            if (raw.Length < HeaderLength || head[0] != 116 || head[1] != 116 || head[2] != 99 || head[3] != 0)
            {
                throw new Exception("Wrong chunk header!");
            }

            uint storedVersion = BitConverter.ToUInt32(head, 4);
            raw.Position = HeaderLength;
            Inflate();
            plain.Position = 0L;
            version = storedVersion;
            return reader;
        }

        private void Inflate()
        {
            DeflateInputStream stream = inflater ?? new DeflateInputStream(raw, true);
            inflater = null;
            stream.Restart();
            StreamUtils.StreamCopy(stream, plain, buffer);
            if (stream.BytesBuffered == 0)
            {
                inflater = stream;
            }
        }

        internal void WriteBackup(string dir, int chunkX, int chunkZ)
        {
            string path = dir + "/error_backup_" + chunkX + "_" + chunkZ;
            Dump(raw, path + ".comp.bak");
            Dump(plain, path + ".uncomp.bak");
        }

        private static void Dump(MemoryStream source, string path)
        {
            using (Stream target = SdFile.Create(path))
            {
                target.Write(source.GetBuffer(), 0, (int)source.Length);
            }
        }
    }

    [HarmonyPatch(typeof(ChunkSnapshotUtil), "LoadChunk")]
    internal static class LoadChunkScopePatch
    {
        private static void Prefix()
        {
            ChunkReadContext.Current.Depth++;
        }

        private static void Finalizer()
        {
            ChunkReadContext.Current.Depth--;
        }
    }

    [HarmonyPatch(typeof(RegionFileChunkReader), "readIntoLoadStream")]
    internal static class ReadIntoLoadStreamPatch
    {
        private static bool Prefix(RegionFileChunkReader __instance, string _dir, int chunkX, int chunkZ, string ext,
            ref uint version, ref PooledBinaryReader __result)
        {
            RegionFileAccessMultipleChunks access = __instance.regionFileAccess as RegionFileAccessMultipleChunks;
            if (access == null)
            {
                return true;
            }

            ChunkReadContext context = ChunkReadContext.Current;
            try
            {
                __result = context.Read(access, _dir, chunkX, chunkZ, ext, out version);
            }
            catch (Exception e)
            {
                __result = context.Read(access, _dir, chunkX, chunkZ, ext, out version);
                Interlocked.Increment(ref Diagnostics.ChunkReadRetriesRecovered);
                Log.Warning("[MaxChunkAgeDeadlockFix] chunk " + chunkX + "/" + chunkZ + " failed to read and was recovered on retry: "
                    + e.GetType().Name + " " + e.Message);
            }

            return false;
        }
    }

    [HarmonyPatch(typeof(RegionFileChunkReader), "WriteBackup")]
    internal static class WriteBackupPatch
    {
        private static bool Prefix(RegionFileChunkReader __instance, string dir, int chunkX, int chunkZ)
        {
            if (!(__instance.regionFileAccess is RegionFileAccessMultipleChunks))
            {
                return true;
            }

            ChunkReadContext.Current.WriteBackup(dir, chunkX, chunkZ);
            return false;
        }
    }

    [HarmonyPatch(typeof(RegionFileAccessMultipleChunks), "Remove")]
    internal static class FailedLoadRemovePatch
    {
        private static bool Prefix(int _chunkX, int _chunkZ)
        {
            if (ChunkReadContext.Current.Depth <= 0)
            {
                return true;
            }

            Interlocked.Increment(ref Diagnostics.FailedLoadRemovalsBlocked);
            Log.Warning("[MaxChunkAgeDeadlockFix] refused to delete chunk " + _chunkX + "/" + _chunkZ
                + " in region r." + (_chunkX >> 5) + "." + (_chunkZ >> 5)
                + " after a failed read, chunk data kept on disk");
            return false;
        }
    }
}
