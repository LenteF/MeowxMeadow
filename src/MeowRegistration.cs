using RWCustom;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine;

namespace MeowxMeadow
{
    public static class MeowRegistration
    {
        private static readonly Regex ValidSoundIdentifierRegex =
            new Regex("^[a-zA-Z0-9_.'-]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static bool IsValidSoundIdentifier(string value) => !string.IsNullOrEmpty(value) && ValidSoundIdentifierRegex.IsMatch(value);

        // ===================================================================
        // CACHÉ EN MEMORIA POR EMISOR
        // ===================================================================
        private static readonly Dictionary<string, Dictionary<string, MeowSoundPackagePayload>> MemorySoundCacheBySender =
            new Dictionary<string, Dictionary<string, MeowSoundPackagePayload>>(StringComparer.Ordinal);

        public static void CacheSoundInMemory(string senderSteamId, string soundId, MeowSoundPackagePayload package)
        {
            if (senderSteamId == null || soundId == null || package == null) return;

            if (!MemorySoundCacheBySender.TryGetValue(senderSteamId, out var soundsBySender))
            {
                soundsBySender = new Dictionary<string, MeowSoundPackagePayload>(StringComparer.Ordinal);
                MemorySoundCacheBySender[senderSteamId] = soundsBySender;
            }

            soundsBySender[soundId] = package;
        }

        public static bool HasSoundInMemory(string senderSteamId, string soundId)
        {
            if (string.IsNullOrEmpty(senderSteamId) || string.IsNullOrEmpty(soundId)) return false;

            return MemorySoundCacheBySender.TryGetValue(senderSteamId, out var soundsBySender)
                && soundsBySender.ContainsKey(soundId);
        }

        // ===================================================================
        // RENOMBRADO DEL ID Y REMAPEO POR EMISOR
        // ===================================================================
        private const string MeowxmSoundPrefix = "meowxm";

        private static readonly Dictionary<string, Dictionary<string, string>> MemoryRemapBySender =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

        private static string SanitizeSteamId(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return "unknown";

            var chars = new List<char>(steamId.Length);
            foreach (char c in steamId)
            {
                if (char.IsLetterOrDigit(c)) chars.Add(c);
            }

            if (chars.Count == 0) return "unknown";

            int maxLen = Math.Min(chars.Count, 32);
            return new string(chars.GetRange(0, maxLen).ToArray());
        }

        public static string ComputeRenamedSoundId(string senderSteamId, string soundId) => $"{MeowxmSoundPrefix}_{SanitizeSteamId(senderSteamId)}_{soundId}";

        public static string GetActiveRemap(string senderSteamId, string soundId)
        {
            if (string.IsNullOrEmpty(senderSteamId) || string.IsNullOrEmpty(soundId)) return null;

            if (MemoryRemapBySender.TryGetValue(senderSteamId, out var remaps) &&
                remaps.TryGetValue(soundId, out string renamedId))
            {
                return renamedId;
            }

            return null;
        }

        public static string GetOrCreateRemap(string senderSteamId, string soundId)
        {
            if (string.IsNullOrEmpty(senderSteamId) || string.IsNullOrEmpty(soundId))
            {
                return soundId;
            }

            if (!MemoryRemapBySender.TryGetValue(senderSteamId, out var remaps))
            {
                remaps = new Dictionary<string, string>(StringComparer.Ordinal);
                MemoryRemapBySender[senderSteamId] = remaps;
            }

            if (remaps.TryGetValue(soundId, out string existing)) return existing;

            string renamedId = ComputeRenamedSoundId(senderSteamId, soundId);
            remaps[soundId] = renamedId;
            return renamedId;
        }

        // ===================================================================
        // REGISTRO EN MEMORIA DEL SoundId
        // ===================================================================
        private sealed class RegisteredMemorySoundEntry
        {
            public string RenamedId;
            public SoundID SoundIdEnum;
            public int SoundIndex;
            public List<AudioClip> Clips = new List<AudioClip>();
            public List<int> InjectedClipsIndices = new List<int>();
        }
        private static readonly Dictionary<string, RegisteredMemorySoundEntry> RegisteredMemorySounds = new Dictionary<string, RegisteredMemorySoundEntry>(StringComparer.Ordinal);

        public static bool RegisterReceivedSound(string senderSteamId, string soundId, MeowSoundPackagePayload package)
        {
            if (string.IsNullOrEmpty(senderSteamId) || string.IsNullOrEmpty(soundId) || package == null) return false;

            try
            {
                string renamedId = ComputeRenamedSoundId(senderSteamId, soundId);

                if (RegisteredMemorySounds.ContainsKey(renamedId))
                {
                    return true;
                }

                if (!InjectSoundPackageFromMemory(renamedId, package, out RegisteredMemorySoundEntry entry) ||
                    entry == null || entry.Clips == null)
                {
                    Plugin.Logger.LogWarning($"[MeowRegistration] Sonido '{soundId}' de {senderSteamId}: no se pudo registrar en memoria. Se usará el sonido por defecto.");
                    return false;
                }

                CacheSoundInMemory(senderSteamId, soundId, package);
                GetOrCreateRemap(senderSteamId, soundId);
                RegisteredMemorySounds[renamedId] = entry;

                Plugin.Logger.LogInfo($"[MeowRegistration] Sonido '{soundId}' registrado en memoria como '{renamedId}' ({entry.Clips.Count} muestras).");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError($"[MeowRegistration] Error al registrar el sonido '{soundId}' en memoria: {ex}");
                return false;
            }
        }

        private static bool InjectSoundPackageFromMemory(string renamedId, MeowSoundPackagePayload package, out RegisteredMemorySoundEntry registeredEntry)
        {
            registeredEntry = null;
            var soundLoader = Custom.rainWorld?.processManager?.soundLoader;

            if (soundLoader == null || string.IsNullOrEmpty(renamedId) || package == null || package.Samples == null || package.Samples.Count == 0)
            {
                Plugin.Logger.LogWarning($"[MeowRegistration] Parámetros inválidos para inyectar '{renamedId}' en SoundLoader.");
                return false;
            }

            try
            {
                SoundID soundId = new SoundID(renamedId, register: true);
                int soundIndex = soundId.Index;
                if (soundIndex < 0)
                {
                    Plugin.Logger.LogError($"[MeowRegistration] SoundID '{renamedId}' tiene un índice inválido ({soundIndex}).");
                    return false;
                }

                var existingClipsByName = new Dictionary<string, int>(StringComparer.Ordinal);
                if (soundLoader.allAudio != null)
                {
                    for (int i = 0; i < soundLoader.allAudio.Length; i++)
                    {
                        var audioData = soundLoader.allAudio[i];
                        if (audioData.audio != null && audioData.audio.Length > 0 && audioData.audio[0] != null && 
                            !string.IsNullOrEmpty(audioData.name) && !existingClipsByName.ContainsKey(audioData.name))
                        {
                            existingClipsByName[audioData.name] = i;
                        }
                    }
                }
                else
                {
                    soundLoader.allAudio = Array.Empty<SoundLoader.ClipLoadData>();
                }

                var instructions = new List<SoundLoader.SoundPlayInstruction>(package.Samples.Count);
                var newClipsToInject = new List<SoundLoader.ClipLoadData>();
                var createdClips = new List<AudioClip>();
                var injectedClipIndices = new List<int>();
                int startIndexForNewClips = soundLoader.allAudio.Length;

                for (int i = 0; i < package.Samples.Count; i++)
                {
                    var sample = package.Samples[i];
                    if (sample == null || string.IsNullOrEmpty(sample.SampleName) || sample.AudioBytes == null || sample.AudioBytes.Length == 0)
                    {
                        continue;
                    }

                    string uniqueClipName = $"{renamedId}_{sample.SampleName}";
                    string[] sampleInit = (sample.SampleParams != null && sample.SampleParams.Length > 0) ? sample.SampleParams : new[] { sample.SampleName, "vol=1", "pitch=1" };

                    int clipIndex;
                    if (existingClipsByName.TryGetValue(uniqueClipName, out int existingIndex))
                    {
                        clipIndex = existingIndex;
                    }
                    else
                    {
                        AudioClip clip = DecodeAudioClipFromMemory(uniqueClipName, sample.Extension, sample.AudioBytes);
                        if (clip == null)
                        {
                            Plugin.Logger.LogWarning($"[MeowRegistration] No se pudo decodificar en RAM '{uniqueClipName}' ({sample.Extension}).");
                            continue;
                        }

                        clip.name = uniqueClipName;
                        createdClips.Add(clip);

                        var newClipData = new SoundLoader.ClipLoadData
                        {
                            name = uniqueClipName,
                            audioClipThroughUnity = true,
                            unityAudioCached = true,
                            audio = new[] { clip }
                        };

                        clipIndex = startIndexForNewClips + newClipsToInject.Count;
                        existingClipsByName[uniqueClipName] = clipIndex;
                        newClipsToInject.Add(newClipData);
                        injectedClipIndices.Add(clipIndex);
                    }

                    instructions.Add(new SoundLoader.SoundPlayInstruction(clipIndex, sampleInit));
                }

                if (instructions.Count == 0)
                {
                    foreach (var c in createdClips)
                    {
                        if (c != null) UnityEngine.Object.Destroy(c);
                    }
                    Plugin.Logger.LogError($"[MeowRegistration] Ninguna muestra válida cargada en memoria para '{renamedId}'.");
                    return false;
                }

                if (newClipsToInject.Count > 0)
                {
                    int oldLength = soundLoader.allAudio.Length;
                    int newLength = oldLength + newClipsToInject.Count;
                    Array.Resize(ref soundLoader.allAudio, newLength);

                    for (int i = 0; i < newClipsToInject.Count; i++)
                    {
                        soundLoader.allAudio[oldLength + i] = newClipsToInject[i];
                    }
                }

                if (soundLoader.soundTriggers == null)
                    soundLoader.soundTriggers = Array.Empty<SoundLoader.SoundTrigger>();

                if (soundIndex >= soundLoader.soundTriggers.Length)
                    Array.Resize(ref soundLoader.soundTriggers, soundIndex + 1);

                string[] triggerInit = (package.HeaderParams != null && package.HeaderParams.Length > 0) ? package.HeaderParams : new[] { renamedId, "vol=1", "pitch=1" };

                soundLoader.soundTriggers[soundIndex] = new SoundLoader.SoundTrigger(
                    soundID: soundId,
                    sounds: instructions.ToArray(),
                    gVol: 1f,
                    soundLoader: soundLoader,
                    initString: triggerInit);

                if (soundLoader.workingTriggers == null)
                    soundLoader.workingTriggers = Array.Empty<bool>();

                if (soundIndex >= soundLoader.workingTriggers.Length)
                    Array.Resize(ref soundLoader.workingTriggers, soundIndex + 1);

                soundLoader.workingTriggers[soundIndex] = true;

                registeredEntry = new RegisteredMemorySoundEntry
                {
                    RenamedId = renamedId,
                    SoundIdEnum = soundId,
                    SoundIndex = soundIndex,
                    Clips = createdClips,
                    InjectedClipsIndices = injectedClipIndices
                };

                Plugin.Logger.LogInfo($"[MeowRegistration] Inyectado en memoria '{renamedId}' (índice {soundIndex}, {instructions.Count} muestras).");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError($"[MeowRegistration] Error inyectando '{renamedId}' en SoundLoader: {ex}");
                return false;
            }
        }

        private static AudioClip DecodeAudioClipFromMemory(string clipName, string extension, byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
                return null;

            string ext = (extension ?? string.Empty).ToLowerInvariant();

            if (ext == ".wav")
            {
                return DecodeWavToAudioClip(clipName, bytes);
            }

            if (ext == ".ogg")
            {
                return DecodeOggToAudioClip(clipName, bytes);
            }

            return null;
        }

        private static AudioClip DecodeWavToAudioClip(string clipName, byte[] wavBytes)
        {
            if (wavBytes == null || wavBytes.Length < 44)
                return null;

            if (wavBytes[0] != 'R' || wavBytes[1] != 'I' || wavBytes[2] != 'F' || wavBytes[3] != 'F' ||
                wavBytes[8] != 'W' || wavBytes[9] != 'A' || wavBytes[10] != 'V' || wavBytes[11] != 'E')
            {
                return null;
            }

            int channels = 0;
            int sampleRate = 0;
            int bitsPerSample = 0;
            int dataOffset = -1;
            int dataSize = 0;

            int offset = 12;
            while (offset + 8 <= wavBytes.Length)
            {
                string chunkId = System.Text.Encoding.ASCII.GetString(wavBytes, offset, 4);
                int chunkSize = BitConverter.ToInt32(wavBytes, offset + 4);
                int payloadStart = offset + 8;

                if (chunkSize < 0 || payloadStart + chunkSize > wavBytes.Length)
                    break;

                if (chunkId == "fmt " && chunkSize >= 16)
                {
                    channels = BitConverter.ToInt16(wavBytes, payloadStart + 2);
                    sampleRate = BitConverter.ToInt32(wavBytes, payloadStart + 4);
                    bitsPerSample = BitConverter.ToInt16(wavBytes, payloadStart + 14);
                }
                else if (chunkId == "data")
                {
                    dataOffset = payloadStart;
                    dataSize = chunkSize;
                    break;
                }

                offset = payloadStart + chunkSize + (chunkSize % 2);
            }

            if (dataOffset < 0 || dataSize <= 0 || channels <= 0 || sampleRate <= 0 || bitsPerSample <= 0)
                return null;

            int bytesPerSample = bitsPerSample / 8;
            int frameSize = bytesPerSample * channels;
            if (frameSize <= 0)
                return null;

            int sampleCount = dataSize / bytesPerSample;
            int sampleFrames = sampleCount / channels;
            if (sampleFrames <= 0)
                return null;

            float[] audioData = new float[sampleCount];

            if (bitsPerSample == 16)
            {
                for (int i = 0; i < sampleCount; i++)
                {
                    short pcm = BitConverter.ToInt16(wavBytes, dataOffset + i * 2);
                    audioData[i] = pcm / 32768f;
                }
            }
            else if (bitsPerSample == 8)
            {
                for (int i = 0; i < sampleCount; i++)
                {
                    audioData[i] = (wavBytes[dataOffset + i] - 128) / 128f;
                }
            }
            else if (bitsPerSample == 24)
            {
                for (int i = 0; i < sampleCount; i++)
                {
                    int idx = dataOffset + i * 3;
                    int val = wavBytes[idx] | (wavBytes[idx + 1] << 8) | (wavBytes[idx + 2] << 16);
                    if ((val & 0x800000) != 0)
                        val |= unchecked((int)0xFF000000);
                    audioData[i] = val / 8388608f;
                }
            }
            else if (bitsPerSample == 32)
            {
                for (int i = 0; i < sampleCount; i++)
                {
                    int pcm32 = BitConverter.ToInt32(wavBytes, dataOffset + i * 4);
                    audioData[i] = pcm32 / 2147483648f;
                }
            }
            else
            {
                Plugin.Logger.LogWarning($"[MeowRegistration] Formato WAV de {bitsPerSample} bits no soportado para '{clipName}'.");
                return null;
            }

            AudioClip clip = AudioClip.Create(clipName, sampleFrames, channels, sampleRate, false);
            if (clip != null)
            {
                clip.SetData(audioData, 0);
            }
            return clip;
        }

        private static AudioClip DecodeOggToAudioClip(string clipName, byte[] oggBytes)
        {
            if (oggBytes == null || oggBytes.Length == 0)
                return null;

            try
            {
                using (var ms = new MemoryStream(oggBytes, writable: false))
                using (var reader = new NVorbis.VorbisReader(ms, closeOnDispose: false))
                {
                    int channels = reader.Channels;
                    int sampleRate = reader.SampleRate;
                    long totalSamplesPerChannel = reader.TotalSamples;

                    if (channels <= 0 || sampleRate <= 0 || totalSamplesPerChannel <= 0)
                        return null;

                    long totalFloatsLong = totalSamplesPerChannel * channels;
                    if (totalFloatsLong <= 0 || totalFloatsLong > int.MaxValue)
                        return null;

                    float[] buffer = new float[(int)totalFloatsLong];
                    int samplesRead = reader.ReadSamples(buffer, 0, buffer.Length);

                    if (samplesRead <= 0)
                        return null;

                    int framesRead = samplesRead / channels;
                    if (framesRead <= 0)
                        return null;

                    AudioClip clip = AudioClip.Create(clipName, framesRead, channels, sampleRate, stream: false);
                    if (clip == null)
                        return null;

                    if (samplesRead < buffer.Length)
                    {
                        float[] trimmed = new float[samplesRead];
                        Array.Copy(buffer, trimmed, samplesRead);
                        clip.SetData(trimmed, 0);
                    }
                    else
                    {
                        clip.SetData(buffer, 0);
                    }

                    return clip;
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning($"[MeowRegistration] Error decodificando OGG en memoria para '{clipName}': {ex.Message}");
                return null;
            }
        }

        public static int WipeAllMemory()
        {
            int released = 0;

            var registeredIds = new List<string>(RegisteredMemorySounds.Keys);
            foreach (string renamedId in registeredIds)
            {
                if (RegisteredMemorySounds.TryGetValue(renamedId, out var entry))
                {
                    UnloadSoundEntry(entry);
                    RegisteredMemorySounds.Remove(renamedId);
                    released++;
                }
            }

            int cachedEntries = 0;
            foreach (var bySender in MemorySoundCacheBySender.Values)
            {
                cachedEntries += bySender.Count;
            }

            MemorySoundCacheBySender.Clear();
            MemoryRemapBySender.Clear();

            return released + cachedEntries;
        }

        public static int ForgetSender(string senderSteamId)
        {
            if (string.IsNullOrEmpty(senderSteamId)) return 0;

            int released = 0;
            string prefix = $"{MeowxmSoundPrefix}_{SanitizeSteamId(senderSteamId)}_";

            var toRemove = new List<string>();
            foreach (string renamedId in RegisteredMemorySounds.Keys)
            {
                if (renamedId.StartsWith(prefix, StringComparison.Ordinal))
                    toRemove.Add(renamedId);
            }

            foreach (string renamedId in toRemove)
            {
                if (RegisteredMemorySounds.TryGetValue(renamedId, out var entry))
                {
                    UnloadSoundEntry(entry);
                    RegisteredMemorySounds.Remove(renamedId);
                    released++;
                }
            }

            int cached = 0;
            if (MemorySoundCacheBySender.TryGetValue(senderSteamId, out var soundsBySender))
            {
                cached = soundsBySender.Count;
                MemorySoundCacheBySender.Remove(senderSteamId);
            }

            MemoryRemapBySender.Remove(senderSteamId);

            return released + cached;
        }

        private static void UnloadSoundEntry(RegisteredMemorySoundEntry entry)
        {
            if (entry == null) return;

            var soundLoader = Custom.rainWorld?.processManager?.soundLoader;
            if (soundLoader != null) 
            {
                if (entry.SoundIndex >= 0)
                {
                    if (soundLoader.workingTriggers != null && entry.SoundIndex < soundLoader.workingTriggers.Length)
                    {
                        soundLoader.workingTriggers[entry.SoundIndex] = false;
                    }

                    if (soundLoader.soundTriggers != null && entry.SoundIndex < soundLoader.soundTriggers.Length)
                    {
                        soundLoader.soundTriggers[entry.SoundIndex] = null;
                    }
                }

                if (soundLoader.allAudio != null && entry.InjectedClipsIndices != null)
                {
                    foreach (int clipIdx in entry.InjectedClipsIndices)
                    {
                        if (clipIdx >= 0 && clipIdx < soundLoader.allAudio.Length)
                        {
                            var data = soundLoader.allAudio[clipIdx];
                            data.name = string.Empty;
                            data.audio = null;
                            data.unityAudioCached = false;
                            soundLoader.allAudio[clipIdx] = data;
                        }
                    }
                }
            }

            if (entry.Clips != null)
            {
                foreach (AudioClip clip in entry.Clips)
                {
                    if (clip != null)
                    {
                        try
                        {
                            UnityEngine.Object.Destroy(clip);
                        }
                        catch (Exception ex)
                        {
                            Plugin.Logger.LogWarning($"[MeowRegistration] No se pudo destruir AudioClip '{clip.name}': {ex.Message}");
                        }
                    }
                }
                entry.Clips.Clear();
            }

            entry.InjectedClipsIndices?.Clear();
        }

        // ===================================================================
        // LADO EMISOR
        // ===================================================================

        public static MeowSoundPackagePayload ExportEquippedSoundToDTO(string soundId)
        {
            if (string.IsNullOrEmpty(soundId))
                return null;

            string sourcePath = ResolveSourcePathForSoundId(soundId);
            if (string.IsNullOrEmpty(sourcePath))
            {
                Plugin.Logger.LogWarning($"[MeowRegistration] No se encontró origen local para el soundId '{soundId}'.");
                return null;
            }

            if (!TryResolveSoundDirectories(sourcePath, out string soundsTxtPath, out string audioFolderPath))
            {
                Plugin.Logger.LogWarning($"[MeowRegistration] No se encontró sounds.txt o soundeffects para '{soundId}' desde '{sourcePath}'.");
                return null;
            }

            return BuildPackageFromMatchingAddLines(soundsTxtPath, audioFolderPath, soundId);
        }

        private static string ResolveSourcePathForSoundId(string soundId)
        {
            if (string.IsNullOrEmpty(soundId))
                return null;

            var optionsBySlugcat = MeowFancyMenuUI.GetMeowOptions();
            if (optionsBySlugcat == null)
                return null;

            foreach (var kvp in optionsBySlugcat)
            {
                List<MeowOption> optionsList = kvp.Value;
                if (optionsList == null)
                    continue;

                for (int i = 0; i < optionsList.Count; i++)
                {
                    MeowOption option = optionsList[i];
                    if (option != null && !string.IsNullOrEmpty(option.FilePath) && option.ContainsSoundId(soundId))
                        return option.FilePath;
                }
            }

            return null;
        }

        private static bool TryResolveSoundDirectories(string filePath, out string soundsTxtPath, out string audioFolderPath)
        {
            soundsTxtPath = null;
            audioFolderPath = null;

            if (string.IsNullOrEmpty(filePath))
                return false;

            string jsonDir = Path.GetDirectoryName(filePath);
            string modRootDir = jsonDir != null ? Path.GetDirectoryName(jsonDir) : null;

            if (string.IsNullOrEmpty(modRootDir))
                return false;

            string candidateTxt = Path.Combine(modRootDir, "modify", "soundeffects", "sounds.txt");
            string candidateAudioDir = Path.Combine(modRootDir, "soundeffects");

            if (!File.Exists(candidateTxt) || !Directory.Exists(candidateAudioDir))
                return false;

            soundsTxtPath = candidateTxt;
            audioFolderPath = candidateAudioDir;
            return true;
        }

        private static MeowSoundPackagePayload BuildPackageFromMatchingAddLines(string soundsTxtPath, string audioFolderPath, string targetPackageOrSoundId)
        {
            if (string.IsNullOrEmpty(soundsTxtPath) || !File.Exists(soundsTxtPath) ||
                string.IsNullOrEmpty(audioFolderPath) || !Directory.Exists(audioFolderPath) ||
                string.IsNullOrEmpty(targetPackageOrSoundId))
            {
                return null;
            }

            const string addPrefix = "[ADD]";
            string[] lines = File.ReadAllLines(soundsTxtPath);

            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || !line.StartsWith(addPrefix, StringComparison.Ordinal) || !line.Contains(":"))
                    continue;

                int colonIndex = line.IndexOf(':');
                string headerSection = line.Substring(addPrefix.Length, colonIndex - addPrefix.Length).Trim();
                string samplesSection = line.Substring(colonIndex + 1).Trim();

                string[] headerParts = headerSection.Split('/');
                if (headerParts.Length == 0)
                    continue;

                string packageName = headerParts[0].Trim();
                if (!string.Equals(packageName, targetPackageOrSoundId, StringComparison.Ordinal))
                    continue;

                var package = new MeowSoundPackagePayload
                {
                    SoundId = packageName,
                    HeaderParams = headerParts
                };

                int totalBytes = 0;

                if (!string.IsNullOrEmpty(samplesSection))
                {
                    string[] sampleEntries = samplesSection.Split(',');
                    foreach (string rawSample in sampleEntries)
                    {
                        string cleanSample = rawSample.Trim();
                        if (string.IsNullOrEmpty(cleanSample))
                            continue;

                        string[] sampleParts = cleanSample.Split('/');
                        string sampleName = sampleParts[0].Trim();
                        if (string.IsNullOrEmpty(sampleName))
                            continue;

                        if (!TryReadSampleBytes(audioFolderPath, sampleName, out string ext, out byte[] audioBytes))
                        {
                            Plugin.Logger.LogWarning($"[MeowRegistration] No se encontró '{sampleName}.wav' ni '.ogg' en '{audioFolderPath}' para el paquete '{packageName}'.");
                            continue;
                        }

                        package.Samples.Add(new MeowSoundSamplePayload
                        {
                            SampleName = sampleName,
                            Extension = ext,
                            SampleParams = sampleParts,
                            AudioBytes = audioBytes
                        });

                        totalBytes += audioBytes.Length;
                    }
                }

                if (package.Samples.Count == 0)
                    return null;

                package.TotalBytes = totalBytes;
                return package;
            }

            return null;
        }

        private static bool TryReadSampleBytes(string audioFolderPath, string sampleName, out string extension, out byte[] audioBytes)
        {
            extension = null;
            audioBytes = null;

            if (string.IsNullOrEmpty(audioFolderPath) || !Directory.Exists(audioFolderPath) || string.IsNullOrEmpty(sampleName))
                return false;

            string wavPath = Path.Combine(audioFolderPath, sampleName + ".wav");
            if (File.Exists(wavPath))
            {
                extension = ".wav";
                audioBytes = File.ReadAllBytes(wavPath);
                return true;
            }

            string oggPath = Path.Combine(audioFolderPath, sampleName + ".ogg");
            if (File.Exists(oggPath))
            {
                extension = ".ogg";
                audioBytes = File.ReadAllBytes(oggPath);
                return true;
            }

            return false;
        }
    }

    public sealed class MeowSoundSamplePayload
    {
        public string SampleName;
        public string Extension;
        public string[] SampleParams;
        public byte[] AudioBytes;
    }

    public sealed class MeowSoundPackagePayload
    {
        public string SoundId;
        public string[] HeaderParams;
        public List<MeowSoundSamplePayload> Samples = new List<MeowSoundSamplePayload>();
        public int TotalBytes;
    }
}
