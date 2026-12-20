// Usage: ModelBuilder <fbx folder> <output folder> [Game2 folder] [block name, e.g. MiningCore25]
using System.Runtime.InteropServices;
using System.Runtime.Loader;

// lets the engine's physics run on its own, outside the game
AppContext.SetData("Keen.VRage.Library.UsePerExecutionContextSingletons", true);
AppContext.SetData("Keen.VRage.Library.DefaultMetadataContextAssemblies", "VRage.Core;VRage.Core.Game;VRage.Physics");
var game = args.Length > 2 ? args[2] : @"E:\SteamLibrary\steamapps\common\SpaceEngineers2\Game2";
AssemblyLoadContext.Default.Resolving += (c, n) => { var p = Path.Combine(game, n.Name + ".dll"); return File.Exists(p) ? c.LoadFromAssemblyPath(p) : null; };
AssemblyLoadContext.Default.ResolvingUnmanagedDll += (a, n) => { foreach (var f in new[] { n, n + ".dll", n.Replace(".dll", "") + "64.dll" }) if (NativeLibrary.TryLoad(Path.Combine(game, f), out var h)) return h; return 0; };
Environment.SetEnvironmentVariable("PATH", game + ";" + Environment.GetEnvironmentVariable("PATH"));
return Builder.Run(args[0], args[1], args.Length > 3 ? args[3] : "ScoutCore25");
