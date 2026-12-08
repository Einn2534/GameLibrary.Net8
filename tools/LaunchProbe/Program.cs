using System.Diagnostics;
await File.WriteAllTextAsync(Path.Combine(Environment.CurrentDirectory,"owned-launch-proof.txt"),Process.GetCurrentProcess().Id.ToString());
await Task.Delay(3000);
