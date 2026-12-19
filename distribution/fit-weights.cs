#:project EvalCommon/EvalCommon.csproj

using System.Globalization;
using EvalCommon;

EvalEnv.Init();

var path = args.Length > 0 ? args[0] : Path.Combine(".artifacts", "eval", "features.csv");
var (epochs, pairsPerRequest, l2, learningRate, seed) = (40, 400, 1e-4, 0.5, 20260829);

for (var i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--epochs": epochs = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--pairs": pairsPerRequest = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--l2": l2 = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--lr": learningRate = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--rng": seed = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        default: Console.WriteLine($"error: unknown argument '{args[i]}'"); return 2;
    }
}

if (!File.Exists(path))
{
    Console.WriteLine($"error: no feature file at {path}\n  Produce one with eval-reco-labels.cs --dump-features <path>.");
    return 2;
}

string[] names = ["semantic", "genre", "tag", "author", "quality", "graph", "coread", "taste", "distinct", "avoid", "ease"];
var featureCount = names.Length;
var avoidTagCol = featureCount;
var popCol = featureCount + 1;

var byRequest = new Dictionary<int, (List<double[]> Pos, List<double[]> Neg)>();
var rows = 0;
using (var reader = new StreamReader(path))
{
    var header = reader.ReadLine() ?? string.Empty;
    if (!header.Split(',').Skip(2).Take(featureCount).SequenceEqual(names))
    {
        Console.WriteLine("error: the header does not match this tool's columns. Dump the file again.");
        return 2;
    }
    while (reader.ReadLine() is { } line)
    {
        var parts = line.Split(',');
        if (parts.Length < featureCount + 4) continue;
        var req = int.Parse(parts[0], CultureInfo.InvariantCulture);
        var vec = new double[featureCount + 2];
        for (var f = 0; f <= featureCount + 1; f++) vec[f] = double.Parse(parts[f + 2], CultureInfo.InvariantCulture);
        if (!byRequest.TryGetValue(req, out var b)) byRequest[req] = b = ([], []);
        (parts[1] == "1" ? b.Pos : b.Neg).Add(vec);
        rows++;
    }
}

var usable = byRequest.Where(r => r.Value.Pos.Count > 0 && r.Value.Neg.Count > 0).ToList();
Console.WriteLine($"file     : {path}\nrows     : {rows:N0} candidates over {byRequest.Count:N0} requests\nusable   : {usable.Count:N0} requests have both a positive and a negative in the pool\n");
if (usable.Count == 0) { Console.WriteLine("error: nothing to fit."); return 1; }

for (var f = 0; f < featureCount; f++)
{
    var (min, max) = (double.MaxValue, double.MinValue);
    foreach (var (_, b) in usable)
        foreach (var v in b.Pos.Concat(b.Neg)) { min = Math.Min(min, v[f]); max = Math.Max(max, v[f]); }
    if (max - min < 1e-12)
        Console.WriteLine($"warning: '{names[f]}' is constant at {min:F3} in this file, so its coefficient is not fitted. Do not read the 0 below as a result.");
}
Console.WriteLine();

var shipped = new Dictionary<string, double>
{
    ["semantic"] = 3.0, ["genre"] = 1.0, ["tag"] = 2.0, ["author"] = 0.75, ["quality"] = 0.5,
    ["graph"] = 0.6, ["coread"] = 0.15, ["taste"] = 1.5, ["distinct"] = 0.0, ["avoid"] = 0.0, ["ease"] = 4.0,
};
var baseline = names.Select(n => shipped[n]).ToArray();
Console.WriteLine($"shipped weights rank {PairAccuracy(baseline, false):P2} of pairs correctly.\n");

var fitted = Fit(false);
var withPop = Fit(true);
Report("FITTED (popularity held out - this is the one to test)", fitted, false);
Console.WriteLine();
Report("DIAGNOSTIC (popularity available to the fit)", withPop, true);
Console.WriteLine();

var avoidRel = usable.SelectMany(r => r.Value.Pos).Select(v => v[avoidTagCol]).ToList();
var avoidRest = usable.SelectMany(r => r.Value.Neg).Select(v => v[avoidTagCol]).ToList();
Console.WriteLine($"avoidtag : {avoidRel.Count(v => v > 0) + avoidRest.Count(v => v > 0):N0} of {avoidRel.Count + avoidRest.Count:N0} candidates carry a contrastive avoided tag (mean {avoidRel.DefaultIfEmpty(0).Average():F4} on relevant, {avoidRest.DefaultIfEmpty(0).Average():F4} on the rest)\n");

var scale = Math.Abs(fitted[0]) > 1e-9 ? shipped["semantic"] / fitted[0] : 1.0;
var scaled = fitted.Select(w => w * scale).ToArray();
Console.WriteLine("Rescaled so semantic matches what ships, and rounded for a variant string:\n");
var overrides = new List<string>();
for (var f = 0; f < featureCount; f++)
{
    var val = Math.Round(names[f] == "avoid" ? -scaled[f] : scaled[f], 2);
    var key = names[f] is "taste" or "ease" ? $"{names[f]}weight" : $"w{names[f]}";
    overrides.Add($"{key}={val.ToString("0.##", CultureInfo.InvariantCulture)}");
    Console.WriteLine($"  {names[f],-9} {shipped[names[f]],6:F2} -> {val,6:F2}{(Math.Abs(val - shipped[names[f]]) < 0.01 ? "   (unchanged)" : "")}");
}
Console.WriteLine($"\nTest it, do not ship it:\n  fit:{string.Join(",", overrides)}\n\n  Run that variant against mu-human, reco and a held-out library, and read\n  eval-compare.py's interval. A fit on one label set is a hypothesis.");
return 0;

double[] Fit(bool includePop)
{
    var width = includePop ? featureCount + 1 : featureCount;
    var w = new double[width];
    var acc = new double[width];
    Array.Copy(baseline, w, featureCount);
    var rng = new Random(seed);
    for (var epoch = 0; epoch < epochs; epoch++)
        foreach (var (_, b) in usable)
        {
            var pairs = Math.Min(pairsPerRequest, b.Pos.Count * b.Neg.Count);
            for (var p = 0; p < pairs; p++)
            {
                var (pos, neg) = (b.Pos[rng.Next(b.Pos.Count)], b.Neg[rng.Next(b.Neg.Count)]);
                var margin = 0.0;
                for (var f = 0; f < width; f++) { var idx = f == featureCount ? popCol : f; margin += w[f] * (pos[idx] - neg[idx]); }
                var gs = 1.0 / (1.0 + Math.Exp(margin));
                for (var f = 0; f < width; f++)
                {
                    var idx = f == featureCount ? popCol : f;
                    var grad = (-gs * (pos[idx] - neg[idx])) + (l2 * w[f]);
                    acc[f] += grad * grad;
                    w[f] -= learningRate * grad / (Math.Sqrt(acc[f]) + 1e-8);
                }
            }
        }
    return w;
}

double PairAccuracy(double[] w, bool includePop)
{
    var width = includePop ? featureCount + 1 : featureCount;
    long correct = 0, total = 0;
    foreach (var (_, b) in usable)
        foreach (var pos in b.Pos)
            foreach (var neg in b.Neg)
            {
                var margin = 0.0;
                for (var f = 0; f < width; f++) { var idx = f == featureCount ? popCol : f; margin += w[f] * (pos[idx] - neg[idx]); }
                if (margin > 0) correct++;
                total++;
            }
    return total == 0 ? 0 : (double)correct / total;
}

void Report(string title, double[] w, bool includePop)
{
    Console.WriteLine($"{title}\n{new string('-', title.Length)}\n  pairwise accuracy: {PairAccuracy(w, includePop):P2}");
    for (var f = 0; f < names.Length; f++) Console.WriteLine($"  {names[f],-9} {w[f],8:F4}");
    if (includePop) Console.WriteLine($"  {"pop",-9} {w[featureCount],8:F4}   (negative = prefers famous)");
}
