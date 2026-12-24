using OutputProbe;

// Size probe. Keep every model reachable, without linking the timer or its diagnostics.
var renderer = new Renderer(args[0]);
var count = int.Parse(args[2]);
for (int i = 0; i < Models.Count; ++i)
    Console.WriteLine(renderer.Serialize(Models.Create(i, args[1], count)));
