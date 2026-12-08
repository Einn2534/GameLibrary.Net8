using Library.Host;
using System.Text.Json;
Console.WriteLine(JsonSerializer.Serialize(AudioSessionVolumeService.Snapshot()));
