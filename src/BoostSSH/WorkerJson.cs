using System.Text.Json.Serialization;
using BoostSSH.Terminal;
using BoostSSH.Transport;

namespace BoostSSH;

// Both executables share this wire contract. Native workers never use reflection for JSON.
// Omit null properties explicitly. A missing payload must remain distinct from
// an empty binary payload when using the source-generated base64 writer.
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Packet))]
[JsonSerializable(typeof(FileTransfer))]
[JsonSerializable(typeof(IReadOnlyList<SshFileEntry>))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(TerminalSnapshot))]
internal partial class WorkerJson : JsonSerializerContext { }
