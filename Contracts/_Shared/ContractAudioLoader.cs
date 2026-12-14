using System;
using System.Collections;
using System.IO;
using System.Text;
using BepInEx;
using UnityEngine;
using UnityEngine.Networking;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// Shared runtime loader and RIFF/WAVE PCM decoder for Contracted's loose and embedded audio
    /// (NEW-28). Replaces the duplicated per-contract UnityWebRequestMultimedia coroutines, folder
    /// candidate arrays, and hand-rolled WAV parsers.
    /// </summary>
    internal static class ContractAudioLoader
    {
        private static string _cachedContractAudioRoot;

        internal static AudioType ResolveAudioType(string path)
        {
            string ext = Path.GetExtension(path);
            if (string.Equals(ext, ".ogg", StringComparison.OrdinalIgnoreCase))
                return AudioType.OGGVORBIS;
            if (string.Equals(ext, ".mp3", StringComparison.OrdinalIgnoreCase))
                return AudioType.MPEG;
            if (string.Equals(ext, ".wav", StringComparison.OrdinalIgnoreCase))
                return AudioType.WAV;
            return AudioType.UNKNOWN;
        }

        internal static string[] ContractAudioRoots()
        {
            string assemblyDir = Path.GetDirectoryName(typeof(ContractsBootstrap).Assembly.Location) ?? string.Empty;
            return new[]
            {
                Path.Combine(assemblyDir, "ContractAudio"),
                Path.Combine(Paths.PluginPath, "Y4NGZ-Contracted", "ContractAudio"),
                Path.Combine(Paths.PluginPath, "y4ngz-Y4NGZCompany", "ContractAudio"),
                Path.Combine(Paths.PluginPath, "ContractAudio"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ContractAudio"),
            };
        }

        internal static string ResolveContractAudioPath(string subFolder, string fileName)
        {
            return ResolveContractAudioPath(new[] { subFolder }, fileName, out _);
        }

        internal static string ResolveContractAudioPath(string[] subFolders, string fileName, out string[] roots)
        {
            roots = ContractAudioRoots();
            if (subFolders == null || string.IsNullOrWhiteSpace(fileName))
                return null;

            if (!string.IsNullOrEmpty(_cachedContractAudioRoot))
            {
                for (int f = 0; f < subFolders.Length; f++)
                {
                    if (string.IsNullOrWhiteSpace(subFolders[f]))
                        continue;
                    string cached = Path.Combine(_cachedContractAudioRoot, subFolders[f], fileName);
                    if (File.Exists(cached))
                        return cached;
                }
            }

            for (int f = 0; f < subFolders.Length; f++)
            {
                string subFolder = subFolders[f];
                if (string.IsNullOrWhiteSpace(subFolder))
                    continue;
                for (int r = 0; r < roots.Length; r++)
                {
                    string candidate = Path.Combine(roots[r], subFolder, fileName);
                    if (!File.Exists(candidate))
                        continue;
                    _cachedContractAudioRoot = roots[r];
                    return candidate;
                }
            }

            return null;
        }

        internal static string ResolveContractAudioFolder(string subFolder, string requiredFileName = null)
        {
            if (string.IsNullOrWhiteSpace(subFolder))
                return null;

            string[] roots = ContractAudioRoots();
            if (!string.IsNullOrWhiteSpace(requiredFileName))
            {
                for (int i = 0; i < roots.Length; i++)
                {
                    string dir = Path.Combine(roots[i], subFolder);
                    if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, requiredFileName)))
                        return dir;
                }
            }

            for (int i = 0; i < roots.Length; i++)
            {
                string dir = Path.Combine(roots[i], subFolder);
                if (Directory.Exists(dir))
                    return dir;
            }

            return null;
        }

        internal static IEnumerator LoadClipCoroutine(
            string path,
            Action<AudioClip> onLoaded,
            Action<string> onFailed = null,
            string clipName = null,
            AudioType? overrideType = null,
            Action<double> reportCpuMs = null)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                onFailed?.Invoke("audio path was empty");
                yield break;
            }

            AudioType audioType = overrideType ?? ResolveAudioType(path);
            if (audioType == AudioType.UNKNOWN)
                audioType = AudioType.WAV;

            long requestStart = reportCpuMs != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            UnityWebRequest request = null;
            string setupError = null;
            try
            {
                request = UnityWebRequestMultimedia.GetAudioClip(new Uri(path).AbsoluteUri, audioType);
            }
            catch (Exception ex)
            {
                setupError = $"{ex.GetType().Name}: {ex.Message}";
            }

            if (setupError != null || request == null)
            {
                if (reportCpuMs != null)
                    reportCpuMs(ToMilliseconds(System.Diagnostics.Stopwatch.GetTimestamp() - requestStart));
                onFailed?.Invoke(setupError ?? "Unity returned no request");
                yield break;
            }

            using (request)
            {
                UnityWebRequestAsyncOperation sendOperation = null;
                string sendError = null;
                try
                {
                    sendOperation = request.SendWebRequest();
                }
                catch (Exception ex)
                {
                    sendError = $"{ex.GetType().Name}: {ex.Message}";
                }

                if (reportCpuMs != null)
                    reportCpuMs(ToMilliseconds(System.Diagnostics.Stopwatch.GetTimestamp() - requestStart));

                if (sendError != null || sendOperation == null)
                {
                    onFailed?.Invoke(sendError ?? "Unity returned no async operation");
                    yield break;
                }

                yield return sendOperation;

                long decodeStart = reportCpuMs != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                if (request.result != UnityWebRequest.Result.Success)
                {
                    if (reportCpuMs != null)
                        reportCpuMs(ToMilliseconds(System.Diagnostics.Stopwatch.GetTimestamp() - decodeStart));
                    onFailed?.Invoke(request.error ?? "request failed");
                    yield break;
                }

                AudioClip clip = null;
                string decodeError = null;
                try
                {
                    clip = DownloadHandlerAudioClip.GetContent(request);
                    if (clip != null)
                        clip.name = string.IsNullOrWhiteSpace(clipName) ? Path.GetFileNameWithoutExtension(path) : clipName;
                }
                catch (Exception ex)
                {
                    decodeError = $"{ex.GetType().Name}: {ex.Message}";
                }

                if (decodeError != null)
                {
                    if (clip != null)
                        UnityEngine.Object.Destroy(clip);
                    if (reportCpuMs != null)
                        reportCpuMs(ToMilliseconds(System.Diagnostics.Stopwatch.GetTimestamp() - decodeStart));
                    onFailed?.Invoke(decodeError);
                    yield break;
                }

                if (clip == null)
                {
                    if (reportCpuMs != null)
                        reportCpuMs(ToMilliseconds(System.Diagnostics.Stopwatch.GetTimestamp() - decodeStart));
                    onFailed?.Invoke("decoded null AudioClip");
                    yield break;
                }

                onLoaded?.Invoke(clip);
                if (reportCpuMs != null)
                    reportCpuMs(ToMilliseconds(System.Diagnostics.Stopwatch.GetTimestamp() - decodeStart));
            }
        }

        internal static AudioClip DecodePcmWavFile(string path, string clipName = null)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return null;
            byte[] bytes = File.ReadAllBytes(path);
            return DecodePcmWav(bytes, string.IsNullOrWhiteSpace(clipName) ? Path.GetFileNameWithoutExtension(path) : clipName);
        }

        internal static AudioClip DecodePcmWav(Stream stream, string clipName)
        {
            if (stream == null)
                return null;
            using (var memory = new MemoryStream())
            {
                stream.CopyTo(memory);
                return DecodePcmWav(memory.ToArray(), clipName);
            }
        }

        /// <summary>
        /// Decodes an uncompressed RIFF/WAVE PCM buffer (16-bit, 24-bit, or 32-bit integer PCM,
        /// any channel count/sample rate) into a Unity <see cref="AudioClip"/>.
        /// </summary>
        internal static AudioClip DecodePcmWav(byte[] bytes, string clipName)
        {
            if (bytes == null || bytes.Length < 44
                || bytes[0] != 'R' || bytes[1] != 'I' || bytes[2] != 'F' || bytes[3] != 'F'
                || bytes[8] != 'W' || bytes[9] != 'A' || bytes[10] != 'V' || bytes[11] != 'E')
                return null;

            int channels = 0;
            int sampleRate = 0;
            int bitsPerSample = 0;
            ushort audioFormat = 0;
            int dataOffset = -1;
            int dataLength = 0;

            int pos = 12;
            while (pos + 8 <= bytes.Length)
            {
                string chunkId = Encoding.ASCII.GetString(bytes, pos, 4);
                int chunkSize = BitConverter.ToInt32(bytes, pos + 4);
                int chunkBody = pos + 8;
                if (chunkSize < 0 || chunkBody > bytes.Length)
                    break;

                if (chunkId == "fmt " && chunkBody + 16 <= bytes.Length)
                {
                    audioFormat = BitConverter.ToUInt16(bytes, chunkBody);
                    channels = BitConverter.ToUInt16(bytes, chunkBody + 2);
                    sampleRate = BitConverter.ToInt32(bytes, chunkBody + 4);
                    bitsPerSample = BitConverter.ToUInt16(bytes, chunkBody + 14);
                }
                else if (chunkId == "data")
                {
                    dataOffset = chunkBody;
                    dataLength = Math.Min(chunkSize, bytes.Length - chunkBody);
                }

                long next = (long)chunkBody + chunkSize + (chunkSize & 1);
                if (next <= pos || next > bytes.Length)
                    break;
                pos = (int)next;
            }

            if (audioFormat != 1 || channels <= 0 || sampleRate <= 0 || dataOffset < 0 || dataLength <= 0)
                return null;

            int bytesPerSample = bitsPerSample / 8;
            if (bytesPerSample <= 0 || dataLength < bytesPerSample)
                return null;

            int sampleCount = dataLength / bytesPerSample;
            int frames = sampleCount / channels;
            if (frames <= 0)
                return null;

            var samples = new float[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                int offset = dataOffset + i * bytesPerSample;
                switch (bitsPerSample)
                {
                    case 16:
                        samples[i] = BitConverter.ToInt16(bytes, offset) / 32768f;
                        break;
                    case 24:
                        int sample24 = bytes[offset] | (bytes[offset + 1] << 8) | (bytes[offset + 2] << 16);
                        if ((sample24 & 0x800000) != 0)
                            sample24 |= unchecked((int)0xFF000000);
                        samples[i] = Mathf.Clamp(sample24 / 8388608f, -1f, 1f);
                        break;
                    case 32:
                        samples[i] = Mathf.Clamp(BitConverter.ToInt32(bytes, offset) / 2147483648f, -1f, 1f);
                        break;
                    default:
                        return null;
                }
            }

            AudioClip clip = AudioClip.Create(clipName ?? "Y4NGZ_Wav", frames, channels, sampleRate, stream: false);
            clip.SetData(samples, 0);
            return clip;
        }

        private static double ToMilliseconds(long elapsedTicks)
            => elapsedTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    }
}
