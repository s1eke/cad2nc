using System.Diagnostics;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Collections.Specialized;
using ACadSharp.Entities;
using ACadSharp.IO;
using ACadSharp.Types.Units;
using Cad2Nc.Application;
using Cad2Nc.Application.ViewModels;
using Cad2Nc.Core;
using NetTopologySuite.Geometries;
using VersionId = ACadSharp.ACadVersion;
using Drawing = ACadSharp.CadDocument;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
// Release benchmark with independent 2.9.1 output oracles. No user profile or input files are opened.
var scratch = Directory.CreateTempSubdirectory("cad2nc-bench-");
try
{
    RunBenchmarks(scratch.FullName);
}
finally
{
    scratch.Delete(recursive: true);
}

static void RunBenchmarks(string dir)
{
    var expected = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "outputs-2.9.1.txt")).ToHashSet(StringComparer.Ordinal);
    void Verify(string line)
    {
        if (!expected.Remove(line)) throw new InvalidDataException($"NC baseline mismatch: {line}");
    }

    var config = ConfigurationDefaults.Lnc();
    var importer = new CadImporter(ImportOptions.Interactive());
    var f = new GeometryFactory();
    Console.WriteLine($"# .NET {Environment.Version}, {Environment.ProcessorCount} CPUs, CAD2NC {typeof(CadDocument).Assembly.GetName().Version}");
    Console.WriteLine("stage,n,reps,median_ms,median_MiB,min_ms,max_ms,detail");
    void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    void Measure(string name, int size, Func<string> run, int n = 5)
    {
        run();
        var ms = new double[n];
        var mib = new double[n];
        var detail = "";
        for (var i = 0; i < n; i++)
        {
            var alloc = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            detail = run();
            ms[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            mib[i] = (GC.GetAllocatedBytesForCurrentThread() - alloc) / 1048576d;
        }
        Array.Sort(ms);
        Array.Sort(mib);
        Console.WriteLine($"{name},{size},{n},{ms[n / 2]:F3},{mib[n / 2]:F3},{ms[0]:F3},{ms[^1]:F3},{detail}");
    }
    static Drawing Grid(int count, VersionId version = VersionId.AC1032)
    {
        var drawing = new Drawing(version);
        drawing.Header.InsUnits = UnitsType.Millimeters;
        void Rect(int x, int y, int w, int h)
        {
            var r = new LwPolyline { IsClosed = true };
            r.Vertices.AddRange([new(x, y), new(x + w, y), new(x + w, y + h), new(x, y + h)]);
            drawing.Entities.Add(r);
        }
        Rect(0, 0, 1220, 2440);
        int cols = (int)Math.Ceiling(Math.Sqrt(count * 0.5));
        int rows = (count + cols - 1) / cols;
        int dx = 1200 / cols, dy = 2420 / rows;
        for (int i = 0; i < count; i++) Rect(15 + (i % cols) * dx, 15 + (i / cols) * dy, dx - 12, dy - 12);
        return drawing;
    }
    string MakeGrid(int count)
    {
        var file = Path.Combine(dir, $"grid-{count}.dxf");
        using var writer = new DxfWriter(file, Grid(count), false);
        writer.Write();
        return file;
    }

    {
        for (int seed = 1; seed <= 12; seed++)
        {
            var random = new Random(seed);
            var tx = seed % 3 == 0 ? 10000000.027 : 0;
            var ty = seed % 2 == 0 ? -390723.5 : 0;
            var items = new List<Contour>();
            void Box(double x, double y, double w, double h, bool stock = false, bool hole = false)
            {
                x += tx; y += ty;
                items.Add(new Contour("P" + items.Count, "PARTS", f.CreatePolygon(new Coordinate[] { new(x, y), new(x + w, y), new(x + w, y + h), new(x, y + h), new(x, y) }), stock, defaultCutSide: hole ? CutSide.Inside : CutSide.Outside));
            }
            Box(0, 0, 1220, 2440, true);
            int size = seed % 2 == 0 ? 140 : 200;
            for (int j = 0; j < 25; j++)
            {
                int col = j % 5, row = j / 5;
                double x = col * size + 4 + random.NextDouble() * 15;
                double y = row * size * (seed % 3 == 0 ? 1 : 2) + 4 + random.NextDouble() * 25;
                double w = size - 52 + random.NextDouble() * 8, h = size - 60 + random.NextDouble() * 10;
                Box(x, y, w, h);
                if (j % 3 != 0) Box(x + 15, y + 15, w / 3, h / 3, hole: true);
            }
            var doc = new CadDocument("holes.dxf", "test", items.ToImmutableArray(), []);
            foreach (var cfg in new[] { config, ConfigurationDefaults.Legacy() })
            {
                var plan = ToolpathPlanner.Generate(new PlanningRequest(doc, cfg, doc.DefaultSelection));
                var p = NcGenerator.GenerateResult(plan);
                string Digest(string s) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(s)));
                Verify($"# mixed {cfg.Machine.Profile} seed={seed} count={plan.Toolpaths.Length} {Digest(p.MachineCode)} {Digest(p.Code)}");
            }
        }
    }

    {
        foreach (var count in new[] { 99, 499, 999, 1999 })
        {
            var file = MakeGrid(count);
            var result = importer.Load(file);
            int n = result.Document.Contours.Length;
            Check(n == count + 1, $"grid mismatch {count} {n}");
            Measure("dxf-interactive", n, () => importer.Load(file).Document.Contours.Length.ToString());
            var store = new UserStore(Path.Combine(dir, "sandbox-user"));
            WorkbenchSession NewSession() => new(store, new FromMemory(result));
            foreach (bool attachEarly in new[] { true, false })
            {
                Measure(attachEarly ? "live-vm" : "attach-after-load", n, () =>
                {
                    using var session = NewSession();
                    if (!attachEarly) session.LoadCadAsync(file).GetAwaiter().GetResult();
                    using var vm = new WorkbenchViewModel(session);
                    int adds = 0, resets = 0, filtered = 0, props = 0;
                    vm.PropertyChanged += (_, e) => props++;
                    vm.FilteredContours.CollectionChanged += (_, e) => { if (e.Action == NotifyCollectionChangedAction.Add) adds++; if (e.Action == NotifyCollectionChangedAction.Reset) resets++; };
                    vm.ContourFilterApplied += (_, e) => filtered++;
                    if (attachEarly) session.LoadCadAsync(file).GetAwaiter().GetResult();
                    Check(vm.FilteredContours.Count == n && vm.IncludedContourCount == count, "VM inconsistency");
                    if (attachEarly) Check(adds == 0 && resets == 1, "Filtered rows must publish one snapshot");
                    return attachEarly ? $"adds={adds} resets={resets} filter={filtered} vmprops={props}" : "control only";
                });
            }
            using var s = NewSession();
            s.LoadCadAsync(file).GetAwaiter().GetResult();
            using var vmodel = new WorkbenchViewModel(s);
            int p = 0, k = 0, focus = 0;
            s.PropertyChanged += (_, e) => k++;
            vmodel.PropertyChanged += (_, e) => p++;
            vmodel.SelectedContourIds.CollectionChanged += (_, e) => focus++;
            Measure("one-edit", n, () =>
            {
                p = k = 0;
                var row = s.Contours.First(c => !c.IsOuterCandidate);
                row.IsIncluded = !row.IsIncluded;
                return $"session={k} vm={p}";
            });
            Measure("viewport-60", n, () =>
            {
                p = k = 0;
                for (int j = 0; j < 60; j++) s.CurrentView = s.CurrentView with { HasViewport = true, CenterX = s.CurrentView.CenterX + 1 };
                return $"session={k} vm={p}";
            });
            Measure("focus-all", n, () =>
            {
                focus = 0;
                vmodel.SetSelectedContours(vmodel.SelectedContourIds.Count == 0 ? s.Contours.Select(r => r.Id) : []);
                Check(focus == 1, "Selection must publish one change");
                return $"selectionUpdates={focus}";
            });
        }
    }

    {
        string Hash(string s) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(s)));
        string MachineHash(ToolpathPlan plan) => Hash(NcGenerator.GenerateResult(plan).MachineCode);
        void Plan(CadDocument d, string label, int n)
        {
            var req = new PlanningRequest(d, config, d.DefaultSelection);
            var control = req with { Config = config with { Machining = config.Machining with { PrioritizePartStability = false } } };
            ToolpathPlan result = null!;
            string Generate(PlanningRequest r)
            {
                result = ToolpathPlanner.Generate(r);
                return $"routes={result.Toolpaths.Length} pts={result.Toolpaths.Sum(t => t.Points.Length)}";
            }
            Measure(label + "-control", n, () => Generate(control));
            Measure(label + "-default", n, () => Generate(req), 3);
            Verify($"# machine {label} {n} {MachineHash(result)}");
            Measure(label + "-validate", n, () =>
            {
                var program = NcGenerator.GenerateResult(result).Playback;
                return $"motions={program.Motions.Length}";
            }, 3);
        }

        {
            foreach (int n in new[] { 10, 50, 100, 200 })
            {
                var file = Path.Combine(dir, $"grid-{n}.dxf");
                if (!File.Exists(file)) MakeGrid(n);
                Plan(importer.Load(file).Document, "rect", n);
            }
            Plan(importer.Load(Path.Combine(AppContext.BaseDirectory, "lnc_sheet_mm.dxf")).Document, "sample", 2);
            foreach (int n in new[] { 3, 7, 11, 17, 25 })
            {
                var rng = new Random(n);
                double dx = 1_000_012.3456, dy = -8_000_000.1234;
                var cs = new List<Contour>();
                Point2 V(double x, double y) => new(dx + x, dy + y);
                void Add(Contour c) => cs.Add(c);
                Contour Poly(string id, bool sheet, params Point2[] points) => new Contour(id, "P", f.CreatePolygon(points.Append(points[0]).Select(q => new Coordinate(q.X, q.Y)).ToArray()), sheet);
                Add(Poly("S", true, V(0, 0), V(1220, 0), V(1220, 2440), V(0, 2440)));
                for (int j = 0; j < n; j++)
                {
                    int ix = j % 5, iy = j / 5;
                    double x = 120 + ix * 240, y = 200 + iy * 435, h = 50 + rng.NextDouble() * 100, w = 50 + rng.NextDouble() * 45;
                    Add(Poly($"P{j}", false, V(x - w, y - h), V(x + w, y - h + 1.005), V(x + w, y + h + 0.045), V(x - w, y + h)));
                }
                var doc = new CadDocument("skew.dxf", "skew", cs.ToImmutableArray(), []);
                foreach (var cfg in new[] { config, ConfigurationDefaults.Legacy() })
                {
                    var plan = ToolpathPlanner.Generate(new PlanningRequest(doc, cfg, doc.DefaultSelection));
                    Verify($"# machine skew-{cfg.Machine.Profile} {n} {MachineHash(plan)}");
                }
            }
        }

        {
            foreach (int n in new[] { 64, 128, 256, 512, 1024 })
            {
                var coords = Enumerable.Range(0, n).Select(i => new Coordinate(600 + 400 * Math.Cos(i * Math.Tau / n), 1100 + 400 * Math.Sin(i * Math.Tau / n))).ToList();
                coords.Add(coords[0].Copy());
                var sheet = new Contour("S", "S", f.CreatePolygon([new(0, 0), new(1220, 0), new(1220, 2440), new(0, 2440), new(0, 0)]), true);
                var part = new Contour("P", "P", f.CreatePolygon(coords.ToArray()));
                Plan(new CadDocument("poly.dxf", "hash", [sheet, part], []), "regular", n);
            }
        }
    }

    {
        foreach (var n in new[] { 10_000, 100_000, 300_000 })
        {
            var sb = new StringBuilder("G21 G90 G17\nG00 X0 Y0 Z5\n");
            for (int i = 0; i < n; i++) sb.Append(i % 2 == 0 ? "G01 X100 Y10 F1000\n" : "G01 X0 Y0 F1000\n");
            sb.Append("M30\n");
            var text = sb.ToString();
            Measure("nc-parse", n, () =>
            {
                var doc = NcDocumentReader.Parse(text);
                Check(doc.Program?.Motions.Length == n, doc.PlaybackError ?? $"motions={doc.Program?.Motions.Length}");
                return $"chars={text.Length} lines={doc.Lines.Count}";
            }, 5);
        }
        using var s = new WorkbenchSession(new UserStore(Path.Combine(dir, "sandbox-user")));
        using var v = new WorkbenchViewModel(s);
        s.LoadNcAsync(Path.Combine(AppContext.BaseDirectory, "playback.nc")).GetAwaiter().GetResult();
        s.Playback.SetSpeed(1);
        s.Playback.Play();
        int events = 0, updates = 0;
        s.Playback.PropertyChanged += (_, e) => events++;
        v.PropertyChanged += (_, e) => updates++;
        for (int i = 0; i < 30; i++) s.Playback.Advance(TimeSpan.FromSeconds(1d / 30));
        Console.WriteLine($"# 30 ticks: playback={events} vm={updates}");
    }
    Check(expected.Count == 0, $"Missing {expected.Count} NC outputs");
    Console.WriteLine("# All 44 machine outputs and 24 annotated previews match 2.9.1.");
}

sealed class FromMemory(CadImportResult result) : ICadImporter
{
    public Task<CadImportResult> LoadAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(result);
}
