using System;
using System.Collections.Generic;

namespace MeowxMeadow
{
    internal static class MeowSoundGuard
    {
        // ---- Estado de validación por transferencia entrante ----
        private const int MaxSamplesPerPackage = 64;
        private const int MaxChunksPerSample = 256;
        private const int MaxParamsPerList = 64;
        private static readonly HashSet<string> DeferredSounds =
            new HashSet<string>(StringComparer.Ordinal);

        public static bool ValidateIncomingChunk(string transferKey, string soundId, string sampleName, string extension, int sampleIndex, int totalSamples, int chunkIndex, int totalChunks, string[] headerParams, string[] sampleParams, byte[] chunkBytes, int nextTotalBytes, int maxCustomPacketBytes)
        {
            if (string.IsNullOrEmpty(transferKey) || string.IsNullOrEmpty(soundId) || string.IsNullOrEmpty(sampleName))
                return false;

            if (!MeowRegistration.IsValidSoundIdentifier(soundId) || !MeowRegistration.IsValidSoundIdentifier(sampleName))
                return false;

            if (soundId.IndexOfAny(new[] { '/', '\\' }) >= 0 || sampleName.IndexOfAny(new[] { '/', '\\' }) >= 0)
                return false;

            string ext = (extension ?? string.Empty).ToLowerInvariant();
            if (ext != ".wav" && ext != ".ogg")
                return false;

            if (totalSamples <= 0 || totalSamples > MaxSamplesPerPackage || sampleIndex < 0 || sampleIndex >= totalSamples)
                return false;

            if (totalChunks <= 0 || totalChunks > MaxChunksPerSample || chunkIndex < 0 || chunkIndex >= totalChunks)
                return false;

            if (chunkBytes == null || chunkBytes.Length == 0 || nextTotalBytes < 0 || nextTotalBytes > maxCustomPacketBytes)
                return false;

            if ((headerParams != null && headerParams.Length > MaxParamsPerList) ||
                (sampleParams != null && sampleParams.Length > MaxParamsPerList))
                return false;

            return true;
        }

        public static bool ValidateCompletedPackage(string transferKey, MeowSoundPackagePayload completedPackage, int maxCustomPacketBytes)
        {
            if (string.IsNullOrEmpty(transferKey) || completedPackage == null)
                return false;

            if (string.IsNullOrEmpty(completedPackage.SoundId) || !MeowRegistration.IsValidSoundIdentifier(completedPackage.SoundId))
                return false;

            if (completedPackage.Samples == null || completedPackage.Samples.Count == 0 || completedPackage.Samples.Count > MaxSamplesPerPackage)
                return false;

            int totalBytes = 0;

            for (int i = 0; i < completedPackage.Samples.Count; i++)
            {
                var sample = completedPackage.Samples[i];
                if (sample == null || string.IsNullOrEmpty(sample.SampleName))
                    return false;

                if (!MeowRegistration.IsValidSoundIdentifier(sample.SampleName))
                    return false;

                string ext = (sample.Extension ?? string.Empty).ToLowerInvariant();
                if (ext != ".wav" && ext != ".ogg")
                    return false;

                byte[] audioBytes = sample.AudioBytes;
                if (audioBytes == null || audioBytes.Length == 0 || !HasValidAudioSignature(ext, audioBytes))
                    return false;

                totalBytes += audioBytes.Length;
                if (totalBytes > maxCustomPacketBytes)
                    return false;
            }

            if (totalBytes <= 0 || totalBytes > maxCustomPacketBytes)
                return false;

            completedPackage.TotalBytes = totalBytes;
            return true;
        }

        private static bool HasValidAudioSignature(string ext, byte[] bytes)
        {
            if (ext == ".ogg")
            {
                return bytes.Length >= 4 &&
                    bytes[0] == (byte)'O' &&
                    bytes[1] == (byte)'g' &&
                    bytes[2] == (byte)'g' &&
                    bytes[3] == (byte)'S';
            }

            if (ext == ".wav")
            {
                return bytes.Length >= 12 &&
                   bytes[0] == (byte)'R' &&
                   bytes[1] == (byte)'I' &&
                   bytes[2] == (byte)'F' &&
                   bytes[3] == (byte)'F' &&
                   bytes[8] == (byte)'W' &&
                   bytes[9] == (byte)'A' &&
                   bytes[10] == (byte)'V' &&
                   bytes[11] == (byte)'E';
            }

            return false;
        }

        // --- LIMPIEZA ---

        public static void ForgetPlayer(string playerUniqueId)
        {
            if (string.IsNullOrEmpty(playerUniqueId)) return;
            RemoveSoundsWhere(playerUniqueId + "_");
        }

        public static void ForgetTransfer(string transferKey)
        {
            if (string.IsNullOrEmpty(transferKey)) return;
            RemoveSoundsWhere(transferKey + "|");
        }

        public static void ClearAll()
        {
            DeferredSounds.Clear();
        }

        private static void RemoveSoundsWhere(string prefix) 
        {
            if (DeferredSounds.Count == 0) return;

            var toRemove = new List<string>();
            foreach (string key in DeferredSounds)
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                    toRemove.Add(key);
            }

            for (int i = 0; i < toRemove.Count; i++)
            {
                DeferredSounds.Remove(toRemove[i]);
            }
        }
    }
}
