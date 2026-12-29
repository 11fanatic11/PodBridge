using System.Runtime.InteropServices;
using PodBridge.Core.AirPlay;
using PodBridge.Core.Audio;

// Diagnostic tool:
//   podbridge-cli list
//   podbridge-cli pair   <name>...                      (handshake only, makes no sound)
//   podbridge-cli test   <name>... [--seconds N] [--volume V] [--latency MS]   (chime)
//   podbridge-cli stream <name>... [same options]       (whatever the PC is playing)
//   podbridge-cli devices

var started = DateTime.Now;
void Log(string message) => Console.WriteLine($"{(DateTime.Now - started).TotalSeconds,6:F2}  {message}");

var command = args.FirstOrDefault() ?? "list";
var names = new List<string>();
var options = new Dictionary<string, int> { ["seconds"] = 8, ["volume"] = 20, ["latency"] = 500 };
for (int i = 1; i < args.Length; i++)
{
    if (args[i].StartsWith("--")) options[args[i][2..]] = int.Parse(args[++i]);
    else names.Add(args[i]);
}

if (command == "devices")
{
    foreach (var device in LoopbackCapture.Devices()) Console.WriteLine($"{(device.IsInput ? "input " : "output")}  {device.Name}");
    return 0;
}

var found = await Discovery.BrowseAsync(TimeSpan.FromSeconds(3));
if (command == "list")
{
    foreach (var s in found)
        Console.WriteLine($"{s.Name,-20} {s.ModelName,-20} {s.Address,-15} v{s.Version,-8} " +
                          $"supported={s.Supported} password={s.NeedsPassword}");
    return 0;
}

var targets = names.Select(n => found.FirstOrDefault(s => s.Name.Equals(n, StringComparison.OrdinalIgnoreCase))
                                ?? throw new ArgumentException($"no speaker named {n}")).ToList();
if (targets.Count == 0) { Console.WriteLine("name at least one speaker"); return 2; }

if (command == "info")
{
    foreach (var target in targets)
    {
        await using var session = new AirPlaySession(target);
        Console.WriteLine($"== {target.Name} ({target.Model})");
        foreach (var (key, value) in (await session.ReadInfoAsync()).OrderBy(p => p.Key))
        {
            var text = value switch
            {
                byte[] data => $"<{data.Length} bytes>",
                System.Collections.IDictionary => "<dictionary>",
                System.Collections.IList list => $"<list of {list.Count}>",
                _ => value?.ToString(),
            };
            Console.WriteLine($"   {key} = {text}");
        }
    }
    return 0;
}

if (command == "pair")
{
    foreach (var target in targets)
    {
        await using var session = new AirPlaySession(target, Log);
        await session.PairAsync();
    }
    return 0;
}

if (command is not ("test" or "stream")) { Console.WriteLine("unknown command"); return 2; }

LoopbackCapture? capture = command == "stream" ? new LoopbackCapture(null, Log) : null;
IAudioSource source = (IAudioSource?)capture ?? new ChimeSource();
await using var engine = new StreamEngine(source, Log) { LatencyMs = options["latency"] };
engine.SpeakerLost += (s, why) => Log($"LOST {s.Name}: {why}");

var results = await Task.WhenAll(targets.Select(async target =>
{
    try
    {
        await engine.AddAsync(target, new SpeakerSettings { Volume = options["volume"] });
        return true;
    }
    catch (Exception e)
    {
        Log($"FAILED {target.Name}: {e.Message}");
        return false;
    }
}));
if (!results.Any(r => r)) return 1;

for (int i = 0; i < options["seconds"]; i++)
{
    await Task.Delay(1000);
    var status = string.Join("   ", targets.Where(t => engine.Contains(t.Id)).Select(t =>
    {
        var (timing, resent) = engine.Statistics(t.Id);
        return $"{t.Name}: timing={timing} resend={resent}";
    }));
    Log($"peak={engine.Peak:F3} captured={capture?.FramesCaptured}  {status}");
}
return 0;
