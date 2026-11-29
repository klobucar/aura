using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Aura.Desktop.Services;

/// <summary>
/// Source-generated JSON for the files the app keeps on disk: settings.json,
/// servers.json and known_servers.json. Generated code needs no reflection,
/// so the files still load in a trimmed build, where reflection-based
/// System.Text.Json is switched off. The output matches what the reflection
/// serializer wrote, so existing files keep working. (identity.json has its
/// own context inside <see cref="UserIdentity"/>, whose file type is private.)
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(List<ServerBookmark>))]
[JsonSerializable(typeof(ConcurrentDictionary<string, string>))]
internal sealed partial class AuraJsonContext : JsonSerializerContext
{
}
