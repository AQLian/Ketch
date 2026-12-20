#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace Ketch.Unity
{
    internal sealed partial class WindowsKetchBackend
    {
        WindowsKetchJournal journal;
        Exception journalFault;
        bool readableWarning;

        [Serializable] sealed class JournalState
        {
            public int Version = 1, NextId;
            public SavedJob[] Jobs;
            public SavedOwner[] Owners;
        }

        [Serializable] sealed class SavedJob
        {
            public DownloadInfo Info;
            public string Destination, Stage, Md5, Sha;
            public string[] HeaderNames, HeaderValues;
            public bool UseUwr, Hidden, Delete, DiscardStage, Restart;
        }

        [Serializable] sealed class SavedOwner
        {
            public string Path;
            public int Id;
        }

        void CheckJournal()
        {
            if (journalFault != null)
                throw new IOException("Windows Ketch storage is unavailable. Restart after fixing the storage error.", journalFault);
        }

        void Persist()
        {
            if (journal == null) return; // Used only by isolated in-process tests.
            CheckJournal();
            var list = new List<SavedJob>();
            foreach (Job job in jobs.Values)
            {
                var names = new List<string>();
                var values = new List<string>();
                foreach (var entry in job.Headers) { names.Add(entry.Key); values.Add(entry.Value); }
                list.Add(new SavedJob {
                    Info = Copy(job.Info), Destination = job.Destination, Stage = job.Stage, Md5 = job.Md5, Sha = job.Sha,
                    HeaderNames = names.ToArray(), HeaderValues = values.ToArray(), UseUwr = job.UseUwr,
                    Hidden = job.Hidden, Delete = job.Delete, DiscardStage = job.DiscardStage, Restart = job.Restart
                });
            }
            var owners = new List<SavedOwner>();
            foreach (var entry in published) owners.Add(new SavedOwner { Path = entry.Key, Id = entry.Value });
            var state = new JournalState { NextId = nextId, Jobs = list.ToArray(), Owners = owners.ToArray() };
            try { journal.Write(JsonUtility.ToJson(state)); }
            catch (Exception e)
            {
                // Never start or publish other work with changed but uncommitted intent.
                journalFault = e;
                foreach (Job job in jobs.Values) job.Run?.Cancel();
                throw;
            }

            // A best-effort troubleshooting mirror; never opened by Read() or used for recovery.
            try
            {
                foreach (var row in state.Jobs)
                {
                    var uri = WebUri(row.Info.url);
                    row.Info.url = uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped) + "/[redacted]";
                    if (!string.IsNullOrEmpty(row.Info.metaData)) row.Info.metaData = "[redacted]";
                    if (!string.IsNullOrEmpty(row.Info.failureReason)) row.Info.failureReason = "[see in-app status]";
                    for (int i = 0; i < row.HeaderValues.Length; i++) row.HeaderValues[i] = "[redacted]";
                }
                journal.WriteReadable(JsonUtility.ToJson(state, true));
            }
            catch (Exception)
            {
                if (!readableWarning) { Debug.LogWarning("Ketch: could not refresh jobs.readable.json."); readableWarning = true; }
            }
        }

        void Restore()
        {
            string json = journal.Read();
            if (json == null) return;
            var data = JsonUtility.FromJson<JournalState>(json);
            if (data == null || data.Version != 1 || data.NextId < 0 || data.Jobs == null || data.Owners == null)
                throw new InvalidDataException("Invalid Windows Ketch journal; it was not overwritten.");
            nextId = data.NextId;
            foreach (var o in data.Owners) published.Add(o.Path, o.Id);
            foreach (var row in data.Jobs)
            {
                if (row.Info == null || row.Info.id <= 0 || row.Info.id > nextId ||
                    row.HeaderNames == null || row.HeaderValues == null || row.HeaderNames.Length != row.HeaderValues.Length)
                    throw new InvalidDataException("Invalid saved Windows download.");
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < row.HeaderNames.Length; i++) headers.Add(row.HeaderNames[i], row.HeaderValues[i]);
                var job = new Job {
                    Info = row.Info, Url = WebUri(row.Info.url), Headers = headers, Destination = row.Destination, Stage = row.Stage,
                    Md5 = NormalizeHash(row.Md5, 32), Sha = NormalizeHash(row.Sha, 64), UseUwr = row.UseUwr, CanPause = row.Info.supportPauseResume,
                    ExpectedLength = row.Info.expectedLength < 0 ? (long?)null : row.Info.expectedLength,
                    Hidden = row.Hidden, Delete = row.Delete, DiscardStage = row.DiscardStage, Restart = row.Restart
                };
                jobs.Add(job.Info.id, job);
            }

            var removed = new List<int>();
            foreach (var entry in jobs)
            {
                var job = entry.Value;
                if (job.Hidden || job.Info.Status == DownloadStatus.CANCELLED)
                {
                    Cleanup(job);
                    if (job.Hidden) removed.Add(entry.Key);
                    continue;
                }
                if (IsPending(job.Info.Status))
                {
                    if (job.Info.Status != DownloadStatus.PAUSED) Set(job, DownloadStatus.QUEUED);
                    if (job.CanPause && !job.Restart)
                        job.Bytes = PcHttpDownloadTransport.ReadRecoveryBytes(job.Url, job.Stage, job.ExpectedLength ?? job.Info.total);
                    job.Info.downloadedBytes = job.Bytes;
                    job.Info.resumeOffset = 0;
                    job.Info.progress = job.Info.total > 0 ? (int)Math.Min(99, job.Bytes * 100.0 / job.Info.total) : 0;
                }
            }
            foreach (int id in removed) jobs.Remove(id);
            Persist();
        }
    }

    // One process owns the journal. DPAPI protects URLs and custom authentication headers at rest.
    internal sealed class WindowsKetchJournal : IDisposable
    {
        const int MaximumSize = 16 * 1024 * 1024;
        const uint NoUi = 1;
        readonly FileStream lease;
        readonly string path;

        public WindowsKetchJournal(string root)
        {
            Directory.CreateDirectory(root);
            path = Path.Combine(root, "jobs.dat");
            lease = new FileStream(Path.Combine(root, "jobs.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        public string Read()
        {
            if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length > MaximumSize) throw new InvalidDataException("Windows Ketch journal is too large.");
            return Encoding.UTF8.GetString(ConvertDpapi(File.ReadAllBytes(path), false));
        }

        public void Write(string json)
        {
            byte[] encrypted = ConvertDpapi(Encoding.UTF8.GetBytes(json), true);
            if (encrypted.Length > MaximumSize) throw new IOException("Windows Ketch journal is full. Clear old completed jobs.");
            WriteAtomic(path, encrypted);
        }

        public void WriteReadable(string json) =>
            WriteAtomic(Path.Combine(Path.GetDirectoryName(path), "jobs.readable.json"), Encoding.UTF8.GetBytes(json));

        static void WriteAtomic(string path, byte[] encrypted)
        {
            string temp = path + ".tmp";
            try
            {
                using (var f = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    f.Write(encrypted, 0, encrypted.Length);
                    f.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { File.Delete(temp); }
        }

        public void Dispose() => lease.Dispose();

        [StructLayout(LayoutKind.Sequential)]
        struct Blob
        {
            public int Count;
            public IntPtr Data;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool CryptProtectData(ref Blob input, string description, IntPtr entropy,
            IntPtr reserved, IntPtr prompt, uint flags, out Blob output);

        [DllImport("crypt32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy,
            IntPtr reserved, IntPtr prompt, uint flags, out Blob output);

        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr memory);

        static byte[] ConvertDpapi(byte[] bytes, bool encrypt)
        {
            var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            var dst = default(Blob);
            try
            {
                var src = new Blob { Data = handle.AddrOfPinnedObject(), Count = bytes.Length };
                bool ok = encrypt
                    ? CryptProtectData(ref src, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, NoUi, out dst)
                    : CryptUnprotectData(ref src, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, NoUi, out dst);
                if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
                var result = new byte[dst.Count];
                Marshal.Copy(dst.Data, result, 0, dst.Count);
                return result;
            }
            finally { if (dst.Data != IntPtr.Zero) LocalFree(dst.Data); handle.Free(); }
        }
    }
}
#endif
