# MeowxMeadow

A C# **Rain World multiplayer compatibility mod** that brings **Push To Meow** custom sounds to **Rain Meadow**.

In a regular Rain Meadow lobby, players need a way to hear each other's individual Push To Meow sound packs without listening to the same sound pack installed locally. **MeowxMeadow** solves this with a player-identity-based handshake, on-demand audio delivery through Rain Meadow custom packets, chunk reassembly, validation, and runtime sound registration.

It also provides optional profile integration with **DMSxMeadow**, allowing each player's Steam ID-linked Meadow profile to select and prioritize a custom meow setup, plus interoperability with the **Push to Meow - Rain Meadow Compatibility Add-on** by ChrisJedi_py for synchronized meow events.

---

## Key Features & Technical Highlights

* **Player-Specific Meow Profiles (`MeowSerializer`):** Sends an initial handshake containing the sender's Steam ID, Slugcat name, sharing flag, volume multiplier, required sound IDs, and serialized meow configuration. This associates each online player's sound setup with their network identity rather than a local player slot.
* **On-Demand Sound Requests (`MeowTransfer`):** After receiving a handshake, a client requests the sender's required custom sounds when they are not already present in that sender's in-memory cache. Audio assets are transferred only when needed instead of being bundled into every handshake.
* **Chunked Custom Packet Transport:** Uses Rain Meadow's `IUseCustomPackets` interface and the `Meow_SndData` packet channel. Audio data is split into chunks of up to **60,000 bytes**, with a maximum complete sound package size of **2,000,000 bytes (2 MB)**.
* **Reliable Delivery, ACKs & Retries:** Sends chunks through Rain Meadow's reliable network transport, tracks in-flight packets, and uses per-packet acknowledgements. File delivery has a 4-second ACK timeout and up to 6 send attempts; missing-sound requests also retry, with a delayed re-arm cycle after the initial attempts are exhausted.
* **Incoming Audio Validation (`MeowSoundGuard`):** Validates sound identifiers, sample names, file extensions, sample/chunk indices, metadata-list sizes, and aggregate package size. Completed `.wav` and `.ogg` samples are checked for their expected RIFF/WAVE or OggS signatures before registration.
* **Runtime Sound Registration (`MeowRegistration`):** Reassembles received audio in memory, decodes it into Unity `AudioClip` instances, and injects the resulting entries into Rain World's `SoundLoader`. No custom sound files need to be installed on disk by the receiving player.
* **Per-Sender Sound ID Isolation:** Renames received IDs using a sender-specific `meowxm_<SteamID>_<SoundId>` namespace. This prevents different players who use the same original sound ID from overwriting or colliding with each other's runtime registrations.
* **DMSxMeadow Profile Integration (`MeowProfileManager` & `MeowFancyMenuUI`):** When DMSxMeadow is installed, players can select a meow option from an added panel in Dress My Slugcat's **Get Fancy** menu. The selected setup and its volume multiplier are saved per Meadow profile and Slugcat.
* **Local Profile Override Priority:** A locally assigned DMSxMeadow profile for a player's Steam ID takes precedence over that player's network-received meow DTO. Remote sounds are used when no local profile override exists, with Push To Meow's default sound resolution available as a fallback.
* **Push To Meow Event Synchronization (`MeowSenderReceiver`):** Hooks Push To Meow's `DoMeow` event and relays locally owned player meows to other lobby members. Remote clients replay the event on the corresponding online player, preserving short/long meow event synchronization.
* **Compatibility with the Existing Rain Meadow Add-on (`LegacyRpcBridge`):** Provides a legacy SoftRPC bridge for the `Push to Meow - Rain Meadow Compatibility Add-on`, allowing clients using the two compatibility approaches to interoperate when synchronizing meow events.
* **Host Gameplay-Setting Synchronization (`MeowxMeadowOptions`):** Transfers the host's Push To Meow gameplay flags through Rain Meadow's host Remix settings. Clients apply the host's settings for the session and restore their locally cached values when leaving the lobby.
* **Session Cleanup & Memory Management:** Clears pending transfers and per-player network state when players disconnect or leave a lobby. Dynamically registered audio clips and sender-specific sound mappings are wiped when returning to the Main Menu.

---

## 🛠️ Technical Architecture

### 1. Handshake & Meow Profile Negotiation (`MeowSerializer`)

* **Identity-Based Metadata:** Builds a `MeadowHandshakeDTO` containing `SteamId`, `Slugcat`, `ShareMeow`, `VolumeMultiplier`, `RequiredSoundIds`, and `MeowDtoJson`.
* **Handshake Lifecycle:** Broadcasts the local profile to lobby members and re-emits it when the active Slugcat changes or a new player joins. Clients can also request a handshake when metadata for an online player is missing.
* **Required Sound Discovery:** Extracts the unique sound IDs referenced by the four meow variants in the DTO: short and long meows, plus short and long slugpup meows.
* **On-Demand Negotiation:** The receiver stores the remote DTO by sender identity and Slugcat. When sharing is enabled in the received handshake, it requests required sound assets that are not already cached for that sender.

### 2. Chunked Audio Transfer Protocol (`MeowTransfer`)

* **Custom Packet Registration:** Implements Rain Meadow's `IUseCustomPackets` interface and subscribes to the `Meow_SndData` channel through `CustomManager`.
* **Asset Export (`MeowRegistration`):** Resolves the local source of a requested Push To Meow sound, reads the corresponding sound definition and audio assets, and builds a network-ready package containing the sound's samples and metadata.
* **Chunk Planning:** Splits each audio sample into payload fragments of at most `60,000` bytes. Each packet carries the sound ID, sample name and extension, packet/sample/chunk indices, total counts, sound metadata, and fragment bytes.
* **Transfer Limits:** Rejects complete sound packages larger than `2,000,000` bytes. Outgoing chunks are queued and paced at a 50 ms interval to avoid flooding the network.
* **Acknowledgement Pipeline:** Each received packet is acknowledged through `RPC_AckSoundFile`. The sender tracks in-flight fragments and retries unacknowledged files after the ACK timeout, up to 6 attempts.
* **Request Recovery:** Missing sound requests use a retry state with a 4-second timeout and up to 6 attempts, then re-arm after a longer delay with jitter rather than being permanently abandoned.

### 3. Validation, Reassembly & Runtime Registration (`MeowSoundGuard` & `MeowRegistration`)

* **Identifier Validation:** Sound IDs and sample names must match `^[a-zA-Z0-9_.'-]+$`; path separators are rejected.
* **Format Validation:** Only `.wav` and `.ogg` samples are accepted. WAV data must contain a `RIFF`/`WAVE` signature, while OGG data must begin with `OggS`.
* **Structural Limits:** Incoming packages are limited to 64 samples, 256 chunks per sample, and 64 entries in each header/sample parameter list. The accumulated audio data must remain within the 2 MB package limit.
* **Ordered Reassembly:** Chunks are stored by sample and chunk index. A package is considered complete only after every expected sample and chunk has arrived; the receiver then assembles the original audio byte arrays and validates the completed package again.
* **Collision-Free Registration:** Received sound IDs are remapped to a sender-specific `meowxm_...` identifier before being registered as Rain World `SoundID` values.
* **In-Memory Audio Loading:** The audio data is decoded into `AudioClip` objects and inserted into `SoundLoader` at runtime. The received package and remapping are cached per sender for later use during the session.

### 4. DMSxMeadow Profiles & Get Fancy UI (`MeowProfileManager` & `MeowFancyMenuUI`)

* **Soft Dependency Detection:** The integration initializes only when DMSxMeadow is present, leaving the core Push To Meow / Rain Meadow networking independent of the profile UI.
* **Steam ID Profile Mapping:** Uses DMSxMeadow's `MeadowProfileManager` to resolve a player's Steam ID to the profile assigned to that identity.
* **Persistent Per-Profile Data:** Stores the selected sound IDs and volume multiplier per profile and Slugcat in `meowcustom.dat`, while synchronizing profile lifecycle operations with DMSxMeadow.
* **Get Fancy Controls:** Adds a meow panel with previous/next option controls, an audio preview button, and a volume slider. Selection and volume changes are saved to the active Meadow profile.
* **Strict Resolution Priority:** When resolving an online player's meow, the mod checks sources in this order:
  1. **Local DMSxMeadow Profile:** A profile assigned locally to that player's Steam ID has the highest priority, including when resolving a remote player's sounds.
  2. **Network-Received Meow DTO:** If no local profile override exists, the mod uses the DTO received in that player's handshake, with sender-specific sound ID remapping applied.
  3. **Push To Meow Fallback:** If a custom sound cannot be resolved, the resolver falls back to the available default Push To Meow sound behavior.

### 5. Meow Event Synchronization & Legacy Compatibility (`MeowSenderReceiver`)

* **Local Event Interception:** Hooks `PushToMeowMain.DoMeow` and checks Rain Meadow's `OnlinePhysicalObject` ownership so only the owning client broadcasts that player's event.
* **Remote Playback:** Receivers resolve the corresponding realized online player and invoke Push To Meow's `DoMeow` with the original short/long event argument.
* **Legacy SoftRPC Bridge:** Registers a compatibility definition using the legacy module GUID expected by the existing Push To Meow / Rain Meadow compatibility layer, allowing the event synchronization bridge to coexist with that add-on.

### 6. Host Settings & Session Lifecycle (`MeowxMeadowOptions` & `Plugin`)

* **Host-Defined Rules:** Encodes Push To Meow gameplay settings into Rain Meadow's host integer settings, including creature alerts, lung drain, panic meows, Oracle reactions, and slugpup behavior flags.
* **Client-Side Application:** Clients wait for the host's `MeowxMeadowOptions` value, cache their local settings, and apply the received flags for the active lobby.
* **Restoration on Exit:** When the client leaves the lobby, its original local Push To Meow settings are restored.
* **Transfer-State Cleanup:** Disconnect and lobby-leave hooks remove pending requests, in-flight packets, incomplete incoming buffers, and per-player lookup state. Returning to the Main Menu also releases dynamically registered audio clips and clears the received-sound caches.

---

## Related Mods & Compatibility

* **Required:** [Push To Meow](https://steamcommunity.com/sharedfiles/filedetails/?id=3257541402) and [Rain Meadow](https://steamcommunity.com/sharedfiles/filedetails/?id=3388224007).
* **Optional profile integration:** [Dress My Slugcat](https://steamcommunity.com/sharedfiles/filedetails/?id=2948971756) and [DMSxMeadow](https://steamcommunity.com/sharedfiles/filedetails/?id=3772996588). The latter provides the Steam ID-linked Meadow profiles used by MeowxMeadow's local override system.
* **Legacy event compatibility:** [Push to Meow - Rain Meadow Compatibility Add-on](https://steamcommunity.com/sharedfiles/filedetails/?id=3440923780). MeowxMeadow includes a compatibility bridge for its meow-event RPCs.

## External Projects

* [Push To Meow — Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3257541402) · [Source Code](https://github.com/Andrew-Eathan/push-to-meow)
* [Rain Meadow — Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3388224007) · [Source Code](https://github.com/henpemaz/Rain-Meadow)
* [DMSxMeadow — Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3772996588) · [Source Code](https://github.com/LenteF/DMSxMeadow)
* [Push to Meow - Rain Meadow Compatibility Add-on — Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3440923780)

---

## ⚙️ Compilation Notes
Target framework: **.NET Framework 4.8**
Dependencies required for compilation:
* `BepInEx.dll`
* `com.rlabrecque.steamworks.net.dll`
* `dmsxmeadow.dll`
* `DressMySlugcat.dll`
* `HOOKS-Assembly-CSharp.dll`
* `ImprovedInput.dll`
* `Mono.Cecil.dll`
* `MonoMod.RuntimeDetour.dll`
* `MonoMod.Utils.dll`
* `Newtonsoft.json.dll`
* `NVorbis.dll`
* `PUBLIC-Assembly-CSharp.dll`
* `PushToMeowMod.dll`
* `Rain Meadow.dll`
* `UnityEngine.dll`
* `UnityEngine.AudioModule.dll`
* `UnityEngine.CoreModule.dll`
