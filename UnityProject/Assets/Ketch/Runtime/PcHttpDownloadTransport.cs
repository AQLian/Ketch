#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ketch.Unity
{
    // One transfer at a time per staging path. The caller owns task state and publication.
    internal sealed class PcHttpDownloadTransport
    {
        private const int BufferSize = 64 * 1024;
        private readonly HttpClient _http;
        private readonly int _readTimeoutMs;

        // Disable automatic decompression/redirects on the supplied handler.
        // Do not set Range, If-Range or other conditional headers as client defaults.
        public PcHttpDownloadTransport(HttpClient http, int readTimeoutMs)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _readTimeoutMs = readTimeoutMs;
        }

        // Success means a complete staging file, NOT a verified/published AssetBundle.
        // Use a dedicated .part path for this attempt; serialize calls for the same path.
        public async Task DownloadToStagingAsync(
            Uri url, string partPath, long expectedLength,
            IReadOnlyDictionary<string, string> headers = null,
            IProgress<long> progress = null, CancellationToken token = default,
            Action<long, string> accepted = null)
        {
            if (url == null || !url.IsAbsoluteUri ||
                (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
                throw new ArgumentException("An absolute HTTP(S) URI is required.", nameof(url));
            if (expectedLength < 0) throw new ArgumentOutOfRangeException(nameof(expectedLength));
            token.ThrowIfCancellationRequested();

            partPath = Path.GetFullPath(partPath);
            string statePath = partPath + ".resume";
            string identity = Fingerprint(url, expectedLength);
            var part = new FileInfo(partPath);
            long existing = part.Exists ? part.Length : 0L;
            var savedTag = ReadStrongTag(statePath, identity);
            long offset = savedTag != null ? ReadCommitted(statePath, existing, expectedLength) : 0;

            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                ApplyHeaders(request, headers);
                if (offset > 0)
                {
                    request.Headers.Range = new RangeHeaderValue(offset, expectedLength - 1);
                    request.Headers.IfRange = new RangeConditionHeaderValue(savedTag);
                }

                using (var response = await _http.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                {
                    var responseTag = response.Headers.ETag;
                    var content = response.Content;
                    if (content == null) throw new InvalidDataException("Missing HTTP response body.");
                    if (response.RequestMessage != null &&
                        !string.Equals(response.RequestMessage.RequestUri?.AbsoluteUri,
                            url.AbsoluteUri, StringComparison.Ordinal))
                        throw new InvalidDataException("Unexpected effective request URL.");
                    foreach (string encoding in content.Headers.ContentEncoding)
                        if (!encoding.Equals("identity", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Non-identity response encoding.");

                    if (response.StatusCode == HttpStatusCode.PartialContent)
                    {
                        var range = content.Headers.ContentRange;
                        if (offset == 0 || range == null ||
                            !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) ||
                            range.From != offset || range.To != expectedLength - 1 ||
                            range.Length != expectedLength ||
                            !IsStrong(responseTag) || !savedTag.Equals(responseTag))
                            throw new InvalidDataException("206 response does not match the requested range/ETag.");
                    }
                    else if (response.StatusCode == HttpStatusCode.OK)
                    {
                        // Range ignored or If-Range failed. Reuse this full body, never append it.
                        if (content.Headers.Contains("Content-Range"))
                            throw new InvalidDataException("Unexpected Content-Range on a 200 response.");
                        offset = 0;
                    }
                    else
                    {
                        throw new HttpRequestException("Download returned HTTP " + (int)response.StatusCode);
                    }

                    long remaining = expectedLength - offset;
                    if (content.Headers.ContentLength is long declared && declared != remaining)
                        throw new InvalidDataException("Content-Length does not match expected response bytes.");

                    using (var input = await content.ReadAsStreamAsync().ConfigureAwait(false))
                    {
                        token.ThrowIfCancellationRequested();
                        if (offset == 0)
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(partPath));
                            // Invalidate the old tag before truncating; save the new tag before writing.
                            File.Delete(statePath);
                        }

                        using (var output = new FileStream(partPath, offset == 0 ? FileMode.Create : FileMode.Open,
                            FileAccess.Write, FileShare.None, BufferSize, useAsync: true))
                        {
                            if (offset > 0 && output.Length < offset)
                                throw new IOException("Staging file shrank while waiting for the response.");
                            // An interrupted OS write can extend length before all bytes are committed.
                            output.SetLength(offset);
                            output.Position = offset;

                            long written = offset;
                            accepted?.Invoke(offset, responseTag?.ToString());
                            progress?.Report(written);
                            byte[] buffer = new byte[BufferSize];
                            long durable = offset;
                            bool rejected = false;
                            var interval = System.Diagnostics.Stopwatch.StartNew();
                            try
                            {
                                while (remaining > 0)
                                {
                                    int read = await ReadAsync(input, buffer, (int)Math.Min(remaining, buffer.Length), token).ConfigureAwait(false);
                                    if (read == 0)
                                        throw new EndOfStreamException("Response ended before the expected byte count.");
                                    // Cancel before each network read, but finish each accepted local disk write.
                                    await output.WriteAsync(buffer, 0, read, CancellationToken.None).ConfigureAwait(false);
                                    remaining -= read;
                                    written += read;
                                    if (IsStrong(responseTag) && interval.ElapsedMilliseconds >= 250 && written - durable >= BufferSize)
                                    {
                                        SaveCommitted(output, statePath, identity, responseTag, written);
                                        durable = written;
                                        interval.Restart();
                                    }
                                    progress?.Report(written);
                                }
                                if (await ReadAsync(input, buffer, 1, token).ConfigureAwait(false) != 0)
                                {
                                    rejected = true;
                                    File.Delete(statePath);
                                    throw new InvalidDataException("Response body is longer than expected.");
                                }
                                output.Flush(true);
                            }
                            catch
                            {
                                if (!rejected && IsStrong(responseTag) && written > durable)
                                {
                                    output.SetLength(written);
                                    SaveCommitted(output, statePath, identity, responseTag, written);
                                }
                                throw;
                            }
                        }
                    }
                    File.Delete(statePath);
                }
            }
        }

        private async Task<int> ReadAsync(Stream input, byte[] buffer, int count, CancellationToken token)
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(_readTimeoutMs);
                try { return await input.ReadAsync(buffer, 0, count, deadline.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
                { throw new TimeoutException("Download body read timed out."); }
            }
        }

        internal static void ApplyHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string> headers)
        {
            if (headers != null)
                foreach (var h in headers)
                {
                    ValidateUserHeader(h.Key);
                    request.Headers.Add(h.Key, h.Value);
                }

            request.Headers.AcceptEncoding.ParseAdd("identity");
        }

        internal static void ValidateUserHeader(string key)
        {
            if (key.Equals("Range", StringComparison.OrdinalIgnoreCase) ||
                        key.StartsWith("If-", StringComparison.OrdinalIgnoreCase) ||
                        key.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase) ||
                        key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("Transport-owned request header: " + key);
        }

        internal static long ReadRecoveryBytes(Uri url, string part, long length)
        {
            if (length <= 0 || !File.Exists(part) || ReadStrongTag(part + ".resume", Fingerprint(url, length)) == null) return 0;
            return ReadCommitted(part + ".resume", new FileInfo(part).Length, length);
        }

        static long ReadCommitted(string state, long existing, long expected)
        {
            var lines = File.ReadAllLines(state);
            return lines.Length == 3 && long.TryParse(lines[2], NumberStyles.None, CultureInfo.InvariantCulture, out long bytes)
                && bytes > 0 && bytes <= existing && bytes < expected ? bytes : 0;
        }

        static void SaveCommitted(FileStream output, string state, string identity, EntityTagHeaderValue tag, long bytes)
        {
            output.Flush(true);
            string temp = state + ".tmp";
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] text = Encoding.UTF8.GetBytes(identity + "\n" + tag + "\n" + bytes.ToString(CultureInfo.InvariantCulture));
                file.Write(text, 0, text.Length);
                file.Flush(true);
            }
            if (File.Exists(state)) File.Replace(temp, state, null);
            else File.Move(temp, state);
        }

        internal static bool IsStrong(EntityTagHeaderValue tag)
            => tag != null && !tag.IsWeak && tag.Tag != "*";

        internal static EntityTagHeaderValue ReadStrongTag(string statePath, string identity)
        {
            if (!File.Exists(statePath)) return null;
            var lines = File.ReadAllLines(statePath);
            return (lines.Length == 2 || lines.Length == 3) && lines[0] == identity &&
                EntityTagHeaderValue.TryParse(lines[1], out var tag) && IsStrong(tag) ? tag : null;
        }

        internal static string Fingerprint(Uri url, long expectedLength)
        {
            // Conservative: changing the URL (even its token) forces a fresh download.
            using (var sha = SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(
                    url.AbsoluteUri + "\n" + expectedLength.ToString(CultureInfo.InvariantCulture))));
        }
    }
}
#endif
