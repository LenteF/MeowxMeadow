using RainMeadow;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace MeowxMeadow
{
    public class MeowTransfer : IUseCustomPackets
    {
        public static readonly string PacketKey = "Meow_SndData";
        private const int MaxCustomPacketBytes = 2000000;
        private const int MaxChunkDataBytes = 60000;

        // --- Throttling de envío ---
        private const float SendIntervalSeconds = 0.05f;
        private static float _nextSendAllowedTime = 0f;

        // --- Reintento por archivo ---
        private const float FileAckTimeoutSeconds = 4f;
        private const int MaxFileAttempts = 6;

        // --- Reintento de la petición inicial ---
        private const float RequestTimeoutSeconds = 4f;
        private const int MaxRequestAttempts = 6;
        // Re-arm: al agotar los reintentos no se abandona; tras un silencio largo (con jitter) se reintenta.
        private const float RequestRearmSeconds = 60f;
        private const float RequestRearmJitter = 20f;

        private static MeowTransfer _instance;

        public bool Active => true;

        public static void Initialize()
        {
            if (_instance == null)
            {
                Plugin.Logger.LogInfo($"[MeowTransfer] Inicializando y suscribiendo CustomPacket '{PacketKey}'.");
                _instance = new MeowTransfer();
                CustomManager.Subscribe(PacketKey, _instance);
            }
        }

        // ===================================================================
        // SOLICITUD
        // ===================================================================

        private class PendingRequest
        {
            public OnlinePlayer Target;
            public string SoundId;
            public float LastRequestTime;
            public int Attempts;
            public bool AnyFileReceived;
            public float RearmInterval;
        }

        private static readonly Dictionary<string, PendingRequest> PendingRequests =
            new Dictionary<string, PendingRequest>(StringComparer.Ordinal);

        private static string RequestKey(string targetUniqueId, string soundId) => $"{targetUniqueId}_{soundId}";

        public static void RequestSoundFromPlayer(OnlinePlayer targetPlayer, string soundId)
        {
            if (targetPlayer == null || string.IsNullOrEmpty(soundId)) return;

            string key = RequestKey(targetPlayer.GetUniqueID(), soundId);
            if (!PendingRequests.TryGetValue(key, out var pending))
            {
                pending = new PendingRequest
                {
                    Target = targetPlayer,
                    SoundId = soundId,
                    RearmInterval = RequestRearmSeconds + UnityEngine.Random.Range(-RequestRearmJitter, RequestRearmJitter)
                };
                PendingRequests[key] = pending;
            }

            pending.Attempts++;
            pending.LastRequestTime = Time.time;
            pending.AnyFileReceived = false;

            targetPlayer.InvokeRPC(MeowSerializer.RPC_RequestSound, MeowSerializer.GetPlayerSteamId(OnlineManager.mePlayer), soundId);
        }

        public static void RetryPendingRequests()
        {
            if (PendingRequests.Count == 0) return;

            var toRemove = new List<string>();
            var toRetry = new List<PendingRequest>();
            
            foreach (var kvp in PendingRequests)
            {
                var pending = kvp.Value;
                if (pending == null || pending.Target == null)
                {
                    toRemove.Add(kvp.Key);
                    continue;
                }

                if (pending.AnyFileReceived)
                {
                    toRemove.Add(kvp.Key);
                    continue;
                }

                if (Time.time - pending.LastRequestTime < RequestTimeoutSeconds) continue;

                if (pending.Attempts >= MaxRequestAttempts)
                {
                    float rearmDelay = pending.RearmInterval > 0f ? pending.RearmInterval : RequestRearmSeconds;
                    if (Time.time - pending.LastRequestTime < rearmDelay) continue;

                    pending.Attempts = 0;
                    pending.RearmInterval = Math.Max(1f, RequestRearmSeconds + UnityEngine.Random.Range(-RequestRearmJitter, RequestRearmJitter));
                }

                toRetry.Add(pending);
            }

            for (int i = 0; i < toRemove.Count; i++)
            {
                PendingRequests.Remove(toRemove[i]);
            }

            for (int i = 0; i < toRetry.Count; i++)
            {
                var pending = toRetry[i];
                if (pending == null || pending.Target == null) continue;
                RequestSoundFromPlayer(pending.Target, pending.SoundId);
            }
        }

        private static void MarkRequestSatisfied(OnlinePlayer sender, string soundId)
        {
            string key = RequestKey(sender.GetUniqueID(), soundId);
            if (PendingRequests.TryGetValue(key, out var pending))
            {
                pending.AnyFileReceived = true;
            }
        }

        // ===================================================================
        // ENVÍO
        // ===================================================================

        private class OutgoingFile
        {
            public OnlinePlayer Target;
            public string SoundId;
            public string FileName;
            public int FileIndex;
            public int TotalFiles;
            public byte[] PacketBytes;
            public float LastSentTime;
            public int Attempts;
        }

        private static readonly Queue<OutgoingFile> OutgoingQueue = new Queue<OutgoingFile>();

        private static readonly Dictionary<string, OutgoingFile> InFlightFiles =
            new Dictionary<string, OutgoingFile>(StringComparer.Ordinal);

        private static readonly Dictionary<string, int> TransfersRemaining =
            new Dictionary<string, int>(StringComparer.Ordinal);

        private static readonly Dictionary<string, int> DroppedFiles =
            new Dictionary<string, int>(StringComparer.Ordinal);

        private static string FileKey(string targetUniqueId, string soundId, int fileIndex) => $"{targetUniqueId}_{soundId}_{fileIndex}";

        public static void SendSoundToPlayer(OnlinePlayer requester, string soundId)
        {
            if (requester == null || string.IsNullOrEmpty(soundId)) return;

            string transferKey = RequestKey(requester.GetUniqueID(), soundId);
            if (TransfersRemaining.ContainsKey(transferKey))
            {
                return;
            }

            var package = MeowRegistration.ExportEquippedSoundToDTO(soundId);
            if (package == null || package.Samples == null || package.Samples.Count == 0)
            {
                Plugin.Logger.LogError($"No se pudieron exportar los datos de sonido de '{soundId}' para enviar a {requester.id}.");
                return;
            }

            int totalBytes = package.TotalBytes;
            if (totalBytes <= 0 || totalBytes > MaxCustomPacketBytes)
            {
                Plugin.Logger.LogWarning($"[MeowTransfer] Paquete de '{soundId}' ({totalBytes} B) rechazado por exceder el límite de {MaxCustomPacketBytes} B.");
                return;
            }

            var sendable = package.Samples
                .Where(s => s != null && s.AudioBytes != null && s.AudioBytes.Length > 0 && s.AudioBytes.Length <= MaxCustomPacketBytes)
                .ToList();

            int totalSamples = sendable.Count;
            if (totalSamples == 0)
            {
                Plugin.Logger.LogWarning($"[MeowTransfer] Ninguna muestra de '{soundId}' es válida para envío.");
                return;
            }

            var plan = new List<(int SampleIndex, MeowSoundSamplePayload Sample, int ChunkIndex, int TotalChunks, byte[] ChunkBytes)>();

            for (int sIdx = 0; sIdx < totalSamples; sIdx++)
            {
                var sample = sendable[sIdx];
                byte[] audio = sample.AudioBytes;
                int totalChunks = (audio.Length + MaxChunkDataBytes - 1) / MaxChunkDataBytes;

                for (int cIdx = 0; cIdx < totalChunks; cIdx++)
                {
                    int offset = cIdx * MaxChunkDataBytes;
                    int length = Math.Min(MaxChunkDataBytes, audio.Length - offset);
                    byte[] chunk = new byte[length];
                    Buffer.BlockCopy(audio, offset, chunk, 0, length);

                    plan.Add((sIdx, sample, cIdx, totalChunks, chunk));
                }
            }

            int totalPackets = plan.Count;
            var builtPackets = new List<(string FileName, int PacketIndex, byte[] Bytes)>(totalPackets);
            Plugin.Logger.LogInfo($"[MeowTransfer/TX] Exportado '{soundId}' ({package.Samples.Count} muestras, {package.TotalBytes} B) -> {totalPackets} paquetes para {requester.id} (uid={requester.GetUniqueID()}).");

            for (int pIdx = 0; pIdx < totalPackets; pIdx++)
            {
                var item = plan[pIdx];
                byte[] packetBytes = BuildSoundPacket(package.SoundId, item.Sample.SampleName, item.Sample.Extension, pIdx, totalPackets, item.SampleIndex, totalSamples, item.ChunkIndex, item.TotalChunks, package.HeaderParams, item.Sample.SampleParams, item.ChunkBytes);

                if (packetBytes == null || packetBytes.Length == 0)
                {
                    Plugin.Logger.LogError($"[MeowTransfer] Falló la serialización del chunk {item.ChunkIndex} de '{item.Sample.SampleName}{item.Sample.Extension}' para '{soundId}'.");
                    return;
                }

                builtPackets.Add(($"{item.Sample.SampleName}{item.Sample.Extension}", pIdx, packetBytes));
            }

            TransfersRemaining[transferKey] = totalPackets;

            for (int i = 0; i < builtPackets.Count; i++)
            {
                var pkt = builtPackets[i];
                OutgoingQueue.Enqueue(new OutgoingFile
                {
                    Target = requester,
                    SoundId = soundId,
                    FileName = pkt.FileName,
                    FileIndex = pkt.PacketIndex,
                    TotalFiles = totalPackets,
                    PacketBytes = pkt.Bytes,
                    Attempts = 0
                });
            }
        }

        private static byte[] BuildSoundPacket(string soundId, string sampleName, string extension, int packetIndex, int totalPackets, int sampleIndex, int totalSamples, int chunkIndex, int totalChunks, string[] headerParams, string[] sampleParams, byte[] chunkBytes)
        {
            string[] safeHeader = headerParams ?? Array.Empty<string>();
            string[] safeSampleParams = sampleParams ?? Array.Empty<string>();
            byte[] safeChunk = chunkBytes ?? Array.Empty<byte>();

            using (var ms = new MemoryStream())
            using (var writer = new BinaryWriter(ms))
            {
                writer.Write(soundId ?? string.Empty);
                writer.Write(sampleName ?? string.Empty);
                writer.Write(extension ?? string.Empty);

                writer.Write(packetIndex);
                writer.Write(totalPackets);

                writer.Write(sampleIndex);
                writer.Write(totalSamples);

                writer.Write(chunkIndex);
                writer.Write(totalChunks);

                writer.Write(safeHeader.Length);
                for (int i = 0; i < safeHeader.Length; i++)
                {
                    writer.Write(safeHeader[i] ?? string.Empty);
                }

                writer.Write(safeSampleParams.Length);
                for (int i = 0; i < safeSampleParams.Length; i++)
                {
                    writer.Write(safeSampleParams[i] ?? string.Empty);
                }

                writer.Write(safeChunk.Length);
                writer.Write(safeChunk);

                return ms.ToArray();
            }
        }

        public static void UpdatePendingTransfers()
        {
            if (Time.time < _nextSendAllowedTime) return;

            if (OutgoingQueue.Count > 0)
            {
                var file = OutgoingQueue.Dequeue();
                if (file == null || file.Target == null)
                {
                    if (file != null)
                    {
                        string targetId = file.Target?.GetUniqueID() ?? string.Empty;
                        string key = FileKey(targetId, file.SoundId, file.FileIndex);
                        CompleteOneFile(key, file);
                    }
                    return;
                }

                SendOneFile(file);
                return;
            }

            OutgoingFile toRetry = null;
            foreach (var kvp in InFlightFiles)
            {
                var f = kvp.Value;
                if (f == null) continue;

                if (f.Target == null)
                {
                    toRetry = null;
                    break;
                }

                if (Time.time - f.LastSentTime < FileAckTimeoutSeconds) continue;

                if (f.Attempts >= MaxFileAttempts)
                {
                    continue;
                }

                toRetry = f;
                break;
            }

            if (toRetry != null)
            {
                SendOneFile(toRetry);
                return;
            }

            var exhausted = InFlightFiles.Where(kvp => kvp.Value == null || kvp.Value.Target == null || kvp.Value.Attempts >= MaxFileAttempts).ToList();
            foreach (var kvp in exhausted)
            {
                var f = kvp.Value;
                if (f != null && f.Target != null)
                {
                    string droppedKey = RequestKey(f.Target.GetUniqueID(), f.SoundId);
                    DroppedFiles[droppedKey] = DroppedFiles.TryGetValue(droppedKey, out int drops) ? drops + 1 : 1;
                }

                CompleteOneFile(kvp.Key, f);
            }
        }

        private static void SendOneFile(OutgoingFile file)
        {
            if (file == null || file.Target == null || file.PacketBytes == null) return;

            if (file.PacketBytes.Length > ushort.MaxValue)
            {
                Plugin.Logger.LogWarning($"[MeowTransfer] Fragmento {file.FileIndex} de '{file.SoundId}' ({file.PacketBytes.Length} B) excede el límite ushort ({ushort.MaxValue} B). Descartando.");
                string targetId = file.Target.GetUniqueID();
                string droppedKey = RequestKey(targetId, file.SoundId);
                DroppedFiles[droppedKey] = DroppedFiles.TryGetValue(droppedKey, out int drops) ? drops + 1 : 1;
                CompleteOneFile(FileKey(targetId, file.SoundId, file.FileIndex), file);
                return;
            }

            file.Attempts++;
            file.LastSentTime = Time.time;

            var packet = new CustomPacket(PacketKey, file.PacketBytes, (ushort)file.PacketBytes.Length);
            Plugin.Logger.LogInfo($"[MeowTransfer] Enviando pkt={file.FileIndex}/{file.TotalFiles} ({file.PacketBytes.Length} B) de '{file.SoundId}' a {file.Target.id} (intento {file.Attempts})");
            OnlineManager.SendCustomData(file.Target, packet, NetIO.SendType.Reliable);

            InFlightFiles[FileKey(file.Target.GetUniqueID(), file.SoundId, file.FileIndex)] = file;
            _nextSendAllowedTime = Time.time + SendIntervalSeconds;
        }

        public static void OnFileAcked(OnlinePlayer fromPlayer, string soundId, int packetIndex)
        {
            if (fromPlayer == null || string.IsNullOrEmpty(soundId))
                return;

            string key = FileKey(fromPlayer.GetUniqueID(), soundId, packetIndex);

            bool found = InFlightFiles.TryGetValue(key, out var file);
            Plugin.Logger.LogInfo($"[MeowTransfer/ACK] OnFileAcked key='{key}' -> foundInFlight={found}");

            if (found)
            {
                CompleteOneFile(key, file);
            }
        }

        private static void CompleteOneFile(string fileKey, OutgoingFile file)
        {
            if (!string.IsNullOrEmpty(fileKey))
            {
                InFlightFiles.Remove(fileKey);
            }

            if (file == null || file.Target == null) return;

            string transferKey = RequestKey(file.Target.GetUniqueID(), file.SoundId);
            if (TransfersRemaining.TryGetValue(transferKey, out int remaining))
            {
                remaining--;
                if (remaining <= 0)
                {
                    TransfersRemaining.Remove(transferKey);
                    if (DroppedFiles.TryGetValue(transferKey, out int drops))
                    {
                        if (drops > 0)
                        {
                            Plugin.Logger.LogWarning($"[MeowTransfer] Paquete '{file.SoundId}' para {file.Target.id} finalizó con {drops} fragmento(s) perdido(s).");
                        }
                        DroppedFiles.Remove(transferKey);
                    }
                }
                else
                {
                    TransfersRemaining[transferKey] = remaining;
                }
            }
        }

        // ===================================================================
        // RECEPCIÓN
        // ===================================================================

        public void ProcessPacket(OnlinePlayer fromPlayer, CustomPacket packet)
        {
            Plugin.Logger.LogInfo($"[MeowTransfer/RX-0] Entrada bruta: fromPlayer={(fromPlayer?.id?.ToString() ?? "null")}, packet={(packet != null ? "ok" : "null")}, key='{(packet?.key ?? "null")}', dataLen={(packet?.data?.Length ?? -1)}, dataSize={(packet?.dataSize ?? -1)}");

            if (fromPlayer == null || packet == null || packet.data == null || packet.data.Length == 0)
            {
                Plugin.Logger.LogWarning($"[MeowTransfer/RX-0] Salida temprana por guardia inicial.");
                return;
            }

            int availableBytes = (packet.dataSize > 0 && packet.dataSize <= packet.data.Length) ? packet.dataSize : packet.data.Length;
            Plugin.Logger.LogInfo($"[MeowTransfer/RX-1] Guardia superada. availableBytes={availableBytes}");

            try
            {
                Plugin.Logger.LogInfo($"[MeowTransfer/RX] ProcessPacket llamado por {fromPlayer?.id} (uid={fromPlayer?.GetUniqueID()}) | pkt.key='{packet?.key}' | bytes={availableBytes}");

                using (var ms = new MemoryStream(packet.data, 0, availableBytes, writable: false))
                using (var reader = new BinaryReader(ms))
                {
                    string soundId = reader.ReadString();
                    string sampleName = reader.ReadString();
                    string extension = reader.ReadString();

                    int packetIndex = reader.ReadInt32();
                    int totalPackets = reader.ReadInt32();

                    int sampleIndex = reader.ReadInt32();
                    int TotalSamples = reader.ReadInt32();

                    int chunkIndex = reader.ReadInt32();
                    int totalChunks = reader.ReadInt32();

                    int headerCount = reader.ReadInt32();
                    if (headerCount < 0 || headerCount > 128)
                    {
                        Plugin.Logger.LogWarning($"[MeowTransfer] CustomPacket de sonido de {fromPlayer.id} RECHAZADO: headerCount inválido ({headerCount}).");
                        return;
                    }

                    string[] headerParams = new string[headerCount];
                    for (int i = 0; i < headerCount; i++)
                    {
                        headerParams[i] = reader.ReadString();
                    }

                    int sampleParamCount = reader.ReadInt32();
                    if (sampleParamCount < 0 || sampleParamCount > 128)
                    {
                        Plugin.Logger.LogWarning($"[MeowTransfer] CustomPacket de sonido de {fromPlayer.id} RECHAZADO: sampleParamCount inválido ({sampleParamCount}).");
                        return;
                    }

                    string[] sampleParams = new string[sampleParamCount];
                    for (int i = 0; i < sampleParamCount; i++)
                    {
                        sampleParams[i] = reader.ReadString();
                    }

                    int dataLength = reader.ReadInt32();
                    if (dataLength <= 0 || dataLength > ms.Length - ms.Position)
                    {
                        Plugin.Logger.LogWarning($"[MeowTransfer] CustomPacket de sonido de {fromPlayer.id} RECHAZADO: dataLength inválido ({dataLength}).");
                        return;
                    }

                    byte[] chunkBytes = reader.ReadBytes(dataLength);

                    if (!MeowRegistration.IsValidSoundIdentifier(soundId) || !MeowRegistration.IsValidSoundIdentifier(sampleName))
                    {
                        Plugin.Logger.LogWarning($"[MeowTransfer] CustomPacket de sonido de {fromPlayer.id} RECHAZADO: soundId='{soundId}' sampleName='{sampleName}' no son válidos.");
                        return;
                    }

                    if (packetIndex < 0 || totalPackets <= 0 || packetIndex >= totalPackets)
                    {
                        Plugin.Logger.LogWarning($"[MeowTransfer] CustomPacket de sonido de {fromPlayer.id} RECHAZADO: índices de paquete inválidos ({packetIndex}/{totalPackets}).");
                        return;
                    }

                    string senderIdentity = MeowSerializer.GetPlayerSteamId(fromPlayer);
                    // TODO: return si jugador está muteado

                    if (!MeowSerializer.IsSteamFriendAllowed(senderIdentity))
                    {
                        return;
                    }

                    OnChunkReceived(fromPlayer, soundId, sampleName, extension, sampleIndex, TotalSamples, chunkIndex, totalChunks, headerParams, sampleParams, chunkBytes);

                    string localIdentity = MeowSerializer.GetPlayerSteamId(OnlineManager.mePlayer);
                    Plugin.Logger.LogInfo($"[MeowTransfer/RX] Chunk procesado '{soundId}' [{packetIndex}/{totalPackets}] de {fromPlayer.id}. Enviando ACK como '{localIdentity}'.");
                    fromPlayer.InvokeRPC(MeowSerializer.RPC_AckSoundFile, localIdentity, soundId, packetIndex);
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError($"[MeowTransfer] Error al procesar CustomPacket de sonido de {fromPlayer?.id}: {ex}");
            }
        }

        private static readonly Dictionary<string, IncomingSoundPackageBuffer> IncomingTransfers = new Dictionary<string, IncomingSoundPackageBuffer>();
        private static readonly HashSet<string> AbortedIncomingTransfers = new HashSet<string>(StringComparer.Ordinal);

        private static void AbortIncomingTransfer(string transferKey)
        {
            IncomingTransfers.Remove(transferKey);
            AbortedIncomingTransfers.Add(transferKey);
            MeowSoundGuard.ForgetTransfer(transferKey);
            Plugin.Logger.LogWarning($"[MeowTransfer] Transferencia {transferKey} ABORTADA: el sonido no se registra y el jugador queda con el sonido por defecto.");
        }

        public static void ForgetPlayer(OnlinePlayer player)
        {
            if (player == null) return;
            string uid = player.GetUniqueID();
            string prefix = $"{uid}_";

            var incompleteKeys = IncomingTransfers.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
                .ToList();

            foreach (string key in incompleteKeys)
            {
                IncomingTransfers.Remove(key);
            }

            var abortedKeys = AbortedIncomingTransfers.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            foreach (var key in abortedKeys) AbortedIncomingTransfers.Remove(key);
            MeowSoundGuard.ForgetPlayer(player.GetUniqueID());

            var outgoingToDrop = InFlightFiles.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            foreach (var key in outgoingToDrop) InFlightFiles.Remove(key);

            var transfersToDrop = TransfersRemaining.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            foreach (var key in transfersToDrop) TransfersRemaining.Remove(key);

            var dropsToDrop = DroppedFiles.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            foreach (var key in dropsToDrop) DroppedFiles.Remove(key);

            var requestsToDrop = PendingRequests.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            foreach (var key in requestsToDrop) PendingRequests.Remove(key);

            if (OutgoingQueue.Count > 0)
            {
                var kept = OutgoingQueue.Where(f => f.Target != player).ToList();
                OutgoingQueue.Clear();
                foreach (var f in kept) OutgoingQueue.Enqueue(f);
            }
        }

        public static void ForgetSenderState(OnlinePlayer player)
        {
            if (player == null) return;
            string uid = player.GetUniqueID();
            string prefix = $"{uid}_";

            var requestsToDrop = PendingRequests.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            foreach (var key in requestsToDrop) PendingRequests.Remove(key);

            var incomingToDrop = IncomingTransfers.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            foreach (var key in incomingToDrop) IncomingTransfers.Remove(key);

            var abortedToDrop = AbortedIncomingTransfers.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            foreach (var key in abortedToDrop) AbortedIncomingTransfers.Remove(key);

            MeowSoundGuard.ForgetPlayer(uid);
        }

        public static void AbortAllOutgoing()
        {
            OutgoingQueue.Clear();
            InFlightFiles.Clear();
            TransfersRemaining.Clear();
            DroppedFiles.Clear();
        }

        public static void ClearAllTransfers()
        {
            PendingRequests.Clear();
            OutgoingQueue.Clear();
            InFlightFiles.Clear();
            TransfersRemaining.Clear();
            DroppedFiles.Clear();
            IncomingTransfers.Clear();
            AbortedIncomingTransfers.Clear();
            MeowSoundGuard.ClearAll();
            _nextSendAllowedTime = 0f;
        }

        private static void OnChunkReceived(OnlinePlayer sender, string soundId, string sampleName, string extension, int sampleIndex, int totalSamples, int chunkIndex, int totalChunks, string[] headerParams, string[] sampleParams, byte[] chunkBytes)
        {
            if (sender == null || string.IsNullOrEmpty(soundId) || chunkBytes == null || chunkBytes.Length == 0)
                return;

            MarkRequestSatisfied(sender, soundId);

            string transferKey = $"{sender.GetUniqueID()}_{soundId}";
            if (AbortedIncomingTransfers.Contains(transferKey))
            {
                return;
            }

            if (!IncomingTransfers.TryGetValue(transferKey, out var packageBuffer))
            {
                packageBuffer = new IncomingSoundPackageBuffer
                {
                    SoundId = soundId,
                    TotalSamples = totalSamples,
                    HeaderParams = headerParams
                };
                IncomingTransfers[transferKey] = packageBuffer;
            }

            if (packageBuffer.HeaderParams == null && headerParams != null)
            {
                packageBuffer.HeaderParams = headerParams;
            }

            if (!packageBuffer.Samples.TryGetValue(sampleIndex, out var sampleBuffer))
            {
                sampleBuffer = new IncomingSoundSampleBuffer
                {
                    SampleName = sampleName,
                    Extension = extension,
                    TotalChunks = totalChunks,
                    SampleParams = sampleParams
                };
                packageBuffer.Samples[sampleIndex] = sampleBuffer;
            }
            else if (sampleBuffer.SampleParams == null && sampleParams != null)
            {
                sampleBuffer.SampleParams = sampleParams;
            }

            bool isNewChunk = !sampleBuffer.Chunks.ContainsKey(chunkIndex);
            int previousChunkLen = isNewChunk ? 0 : sampleBuffer.Chunks[chunkIndex].Length;
            int nextTotalBytes = packageBuffer.AccumulatedBytes - previousChunkLen + chunkBytes.Length;

            if (!MeowSoundGuard.ValidateIncomingChunk(transferKey, soundId, sampleName, extension, sampleIndex, totalSamples, chunkIndex, totalChunks, headerParams, sampleParams, chunkBytes, nextTotalBytes, MaxCustomPacketBytes))
            {
                Plugin.Logger.LogWarning($"[MeowTransfer] Chunk rechazado por MeowSoundGuard para '{soundId}' ({sampleName} [{chunkIndex}/{totalChunks}]) desde {sender.id}. Abortando.");
                AbortIncomingTransfer(transferKey);
                return;
            }

            sampleBuffer.Chunks[chunkIndex] = chunkBytes;
            packageBuffer.AccumulatedBytes = nextTotalBytes;

            if (packageBuffer.IsComplete)
            {
                var completedPackage = new MeowSoundPackagePayload
                {
                    SoundId = packageBuffer.SoundId,
                    HeaderParams = packageBuffer.HeaderParams,
                    TotalBytes = packageBuffer.AccumulatedBytes,
                    Samples = new List<MeowSoundSamplePayload>(packageBuffer.TotalSamples)
                };

                for (int i = 0; i < packageBuffer.TotalSamples; i++)
                {
                    if (!packageBuffer.Samples.TryGetValue(i, out var sb) || sb == null)
                    {
                        Plugin.Logger.LogWarning($"[MeowTransfer] Falta muestra {i} al completar '{soundId}' desde {sender.id}. Abortando.");
                        AbortIncomingTransfer(transferKey);
                        return;
                    }

                    byte[] fullAudioBytes = sb.Assemble();
                    if (fullAudioBytes == null || fullAudioBytes.Length == 0)
                    {
                        Plugin.Logger.LogWarning($"[MeowTransfer] No se pudo reensamblar muestra {i} ('{sb.SampleName}') de '{soundId}'. Abortando.");
                        AbortIncomingTransfer(transferKey);
                        return;
                    }

                    completedPackage.Samples.Add(new MeowSoundSamplePayload
                    {
                        SampleName = sb.SampleName,
                        Extension = sb.Extension,
                        SampleParams = sb.SampleParams,
                        AudioBytes = fullAudioBytes
                    });
                }

                if (!MeowSoundGuard.ValidateCompletedPackage(transferKey, completedPackage, MaxCustomPacketBytes))
                {
                    Plugin.Logger.LogWarning($"[MeowTransfer] Paquete completo de '{soundId}' desde {sender.id} no superó ValidateCompletedPackage. Abortando.");
                    AbortIncomingTransfer(transferKey);
                    return;
                }

                IncomingTransfers.Remove(transferKey);
                MeowSoundGuard.ForgetTransfer(transferKey);

                string senderSteamId = MeowSerializer.GetPlayerSteamId(sender);
                MeowRegistration.RegisterReceivedSound(senderSteamId, soundId, completedPackage);
            }
        }

        private sealed class IncomingSoundSampleBuffer
        {
            public string SampleName;
            public string Extension;
            public int TotalChunks;
            public string[] SampleParams;
            public readonly Dictionary<int, byte[]> Chunks = new Dictionary<int, byte[]>();

            public bool IsComplete => TotalChunks > 0 && Chunks.Count >= TotalChunks;

            public byte[] Assemble()
            {
                int totalLength = 0;
                for (int i = 0; i < TotalChunks; i++)
                {
                    if (!Chunks.TryGetValue(i, out byte[] part) || part == null)
                        return null;
                    totalLength += part.Length;
                }

                byte[] assembled = new byte[totalLength];
                int offset = 0;
                for (int i = 0; i < TotalChunks; i++)
                {
                    byte[] part = Chunks[i];
                    Buffer.BlockCopy(part, 0, assembled, offset, part.Length);
                    offset += part.Length;
                }

                return assembled;
            }
        }

        private sealed class IncomingSoundPackageBuffer
        {
            public string SoundId;
            public int TotalSamples;
            public string[] HeaderParams;
            public int AccumulatedBytes;
            public readonly Dictionary<int, IncomingSoundSampleBuffer> Samples =
                new Dictionary<int, IncomingSoundSampleBuffer>();

            public bool IsComplete
            {
                get
                {
                    if (TotalSamples <= 0 || Samples.Count < TotalSamples)
                        return false;

                    for (int i = 0; i < TotalSamples; i++)
                    {
                        if (!Samples.TryGetValue(i, out var sample) || sample == null || !sample.IsComplete)
                            return false;
                    }

                    return true;
                }
            }
        }
    }
}
