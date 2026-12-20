using System;
// usage: Patcher <ManagedDir> <CoopMod.dll>   (command line wrapper, the real work is in Patch.cs)
if (args.Length < 2) { Console.WriteLine("usage: Patcher <ManagedDir> <CoopMod.dll>"); return 1; }
Patch.Run(args[0], args[1], Console.WriteLine);
return 0;
