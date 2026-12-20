using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using Mono.Cecil;
using Mono.Cecil.Cil;

// usage: Patcher <ManagedDir> <CoopMod.dll>
// Always patches from the pristine Assembly-CSharp.dll.orig, so re-running is deterministic. Patches:
//  1. MainMenuScene.Awake            -> ShadowrunCoop.Bootstrap.Init()                   (loader)
//  2. CommandRecorder.Add(Command)   -> ShadowrunCoop.Sync.OnCommand(cmd.ToString())     (moves, end turn)
//  3. AbilityManager.ActivateAbility -> Sync.OnAbilityTarget / OnAbilityLocation         (abilities, with ability id + hit mod)
//  4. UnityEngine.Random calls inside gameplay classes -> ShadowrunCoop.SyncRandom        (deterministic dice)
public static class Patch
{
    public static void Run(string managed, string coop, Action<string> log)
    {
        string target = Path.Combine(managed, "Assembly-CSharp.dll");
        string backup = target + ".orig";
        if (!File.Exists(backup)) { File.Copy(target, backup); log("backup -> " + backup); }

        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(managed);
        var asm = AssemblyDefinition.ReadAssembly(backup, new ReaderParameters { AssemblyResolver = resolver });
        var coopAsm = AssemblyDefinition.ReadAssembly(coop, new ReaderParameters { AssemblyResolver = resolver });
        var mod = asm.MainModule;

        MethodReference Coop(string type, string name, params string[] paramTypes)
        {
            var t = coopAsm.MainModule.GetType("ShadowrunCoop." + type);
            var m = t.Methods.First(x => x.Name == name && x.Parameters.Count == paramTypes.Length &&
                x.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(paramTypes));
            return mod.ImportReference(m);
        }

        // 1. loader
        var awake = mod.GetType("MainMenuScene").Methods.First(m => m.Name == "Awake");
        {
            var il = awake.Body.GetILProcessor();
            il.InsertBefore(awake.Body.Instructions[0], il.Create(OpCodes.Call, Coop("Bootstrap", "Init")));
            log("1. loader hook in MainMenuScene.Awake");
        }

        // 2. CommandRecorder.Add(Command) -> Sync.OnCommand(cmd.ToString())
        var add = mod.GetType("CommandRecorder").Methods.First(m => m.Name == "Add");
        {
            var objToString = new MethodReference("ToString", mod.TypeSystem.String, mod.TypeSystem.Object) { HasThis = true };
            var il = add.Body.GetILProcessor(); var first = add.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Callvirt, objToString));
            il.InsertBefore(first, il.Create(OpCodes.Call, Coop("Sync", "OnCommand", "System.String")));
            log("2. hook in CommandRecorder.Add");
        }

        // 2b. ownership vetoes: PlayerMotor.WalkPath (bool), TurnDirector.AdvancePlayer (void)
        void Veto(MethodDefinition m, string coopName, Action<ILProcessor, Instruction> pushArg, bool returnsBool)
        {
            var il = m.Body.GetILProcessor(); var first = m.Body.Instructions[0];
            pushArg(il, first);
            il.InsertBefore(first, il.Create(OpCodes.Call, Coop("Sync", coopName, "System.Object")));
            il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));
            if (returnsBool) il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            log("2b. veto " + coopName + " in " + m.DeclaringType.Name + "." + m.Name);
        }
        Veto(mod.GetType("PlayerMotor").Methods.First(m => m.Name == "WalkPath"), "CanWalk", (il, f) => il.InsertBefore(f, il.Create(OpCodes.Ldarg_0)), true);
        Veto(mod.GetType("PlayerMotor").Methods.First(m => m.Name == "BuildPathToTile"), "CanWalk", (il, f) => il.InsertBefore(f, il.Create(OpCodes.Ldarg_0)), false);
        Veto(mod.GetType("TurnDirector").Methods.First(m => m.Name == "AdvancePlayer"), "CanEndTurn", (il, f) => il.InsertBefore(f, il.Create(OpCodes.Ldarg_0)), false);

        // 2c. host-authoritative AI: the guest never runs AI decisions; the host forwards what its AI units do
        Veto(mod.GetType("GumboAgent").Methods.First(m => m.Name == "AgentUpdate"), "AllowAI", (il, f) => il.InsertBefore(f, il.Create(OpCodes.Ldarg_0)), false);
        Veto(mod.GetType("PlayerAI").Methods.First(m => m.Name == "StartRain"), "AllowAI", (il, f) => il.InsertBefore(f, il.Create(OpCodes.Ldarg_0)), false);
        void Notify(MethodDefinition m, string coopName)
        {
            var il = m.Body.GetILProcessor(); var first = m.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, Coop("Sync", coopName, "System.Object")));
            log("2c. hook " + coopName + " in " + m.DeclaringType.Name + "." + m.Name);
        }
        Notify(mod.GetType("PlayerMotor").Methods.First(m => m.Name == "WalkPath"), "OnWalk");
        Notify(mod.GetType("Player").Methods.First(m => m.Name == "AdvancePlayerTurn"), "OnEndTurn");

        // 2d. interactions, conversations, popups
        // Guard: insert `if (!Sync.<name>(this, args...)) return;` at the start of a void method.
        void Guard(MethodDefinition m, string coopName, params string[] argTypes)
        {
            var il = m.Body.GetILProcessor(); var first = m.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            for (int i = 0; i < argTypes.Length; i++) il.InsertBefore(first, il.Create(OpCodes.Ldarg, m.Parameters[i]));
            var ts = new List<string> { "System.Object" }; ts.AddRange(argTypes);
            il.InsertBefore(first, il.Create(OpCodes.Call, Coop("Sync", coopName, ts.ToArray())));
            il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            log("2d. guard " + coopName + " in " + m.DeclaringType.Name + "." + m.Name);
        }
        var io = mod.GetType("InteractableObject");
        Guard(io.Methods.First(m => m.Name == "Interact"), "GuardInteract", "System.Object");
        var cmT = mod.GetType("ConversationManager");
        Guard(cmT.Methods.First(m => m.Name == "SelectResponse"), "GuardCvsSelect", "System.Int32");
        Guard(cmT.Methods.First(m => m.Name == "Continue"), "GuardCvsContinue", "System.Boolean");
        Guard(cmT.Methods.First(m => m.Name == "InputSubmit"), "GuardCvsSubmit", "System.String");
        Guard(cmT.Methods.First(m => m.Name == "InputBack"), "GuardCvsBack");
        Notify(cmT.Methods.First(m => m.Name == "StartConversation"), "OnConvoStart");
        Guard(mod.GetType("FullscreenPopup").Methods.First(m => m.Name == "OnClickMessage"), "GuardPopup", "System.String");
        Guard(mod.GetType("ItemPickupPopup").Methods.First(m => m.Name == "OnClickMessage"), "GuardItemPopup", "System.String");

        // 2e. multi-player dialogue: rewrite name/pronoun tokens for the whole party, and let any player's skills pass a conversation check
        {
            var tx = mod.GetType("Utilities").Methods.First(m => m.Name == "TextExpansion");
            var il = tx.Body.GetILProcessor(); var first = tx.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg, tx.Parameters[0]));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg, tx.Parameters[1]));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg, tx.Parameters[2]));
            il.InsertBefore(first, il.Create(OpCodes.Call, Coop("Sync", "RewriteText", "System.String", "System.Object", "System.Object")));
            il.InsertBefore(first, il.Create(OpCodes.Starg, tx.Parameters[0]));
            log("2e. text rewrite in Utilities.TextExpansion");
            var ev = cmT.Methods.First(m => m.Name == "EvaluateLink");
            var il2 = ev.Body.GetILProcessor(); var first2 = ev.Body.Instructions[0];
            il2.InsertBefore(first2, il2.Create(OpCodes.Ldarg_0));
            il2.InsertBefore(first2, il2.Create(OpCodes.Ldarg, ev.Parameters[0]));
            il2.InsertBefore(first2, il2.Create(OpCodes.Call, Coop("Sync", "EvalOverride", "System.Object", "System.Object")));
            il2.InsertBefore(first2, il2.Create(OpCodes.Brfalse, first2));
            il2.InsertBefore(first2, il2.Create(OpCodes.Ldarg_0));
            il2.InsertBefore(first2, il2.Create(OpCodes.Ldarg, ev.Parameters[0]));
            il2.InsertBefore(first2, il2.Create(OpCodes.Call, Coop("Sync", "EvalAny", "System.Object", "System.Object")));
            il2.InsertBefore(first2, il2.Create(OpCodes.Ret));
            log("2e. any-player conversation checks in ConversationManager.EvaluateLink");

            // 2f. the next scene's path lives in PlayerPrefs ("s_autoLoadFile"), shared by every copy of the game on one pc: the first copy to load a scene
            //     reads AND clears it, the second then loads an empty path (hangs). Keep it in this process's memory instead.
            var settingsT = mod.GetType("Settings");
            foreach (var pair in new[] { ("WriteScenePath", "SetScenePath"), ("ReadScenePath", "GetScenePath"), ("ClearScenePath", "ClearScenePath") })
            {
                var sm = settingsT.Methods.First(m => m.Name == pair.Item1);
                var ils = sm.Body.GetILProcessor(); var f0 = sm.Body.Instructions[0];
                if (sm.Parameters.Count == 1) { ils.InsertBefore(f0, ils.Create(OpCodes.Ldarg_0)); ils.InsertBefore(f0, ils.Create(OpCodes.Call, Coop("Sync", pair.Item2, "System.String"))); }
                else ils.InsertBefore(f0, ils.Create(OpCodes.Call, Coop("Sync", pair.Item2)));
                ils.InsertBefore(f0, ils.Create(OpCodes.Ret));
                log("2f. per-process scene path in Settings." + pair.Item1);
            }
        }

        // 3. AbilityManager.ActivateAbility overloads
        foreach (var m in mod.GetType("AbilityManager").Methods.Where(x => x.Name == "ActivateAbility" && x.IsStatic))
        {
            Veto(m, "CanAct", (il2, f) => il2.InsertBefore(f, il2.Create(OpCodes.Ldarg, m.Parameters[0])), false);   // static: source player is arg 0
            var il = m.Body.GetILProcessor(); var first = m.Body.Instructions[0];
            bool toPlayer = m.Parameters[1].ParameterType.Name == "Player";
            int n = toPlayer ? 6 : 4;                                    // (src, target, item, ability, spendAP, toHit) / (src, tile, item, ability)
            for (int i = 0; i < n; i++) il.InsertBefore(first, il.Create(OpCodes.Ldarg, m.Parameters[i]));
            il.InsertBefore(first, il.Create(OpCodes.Call, toPlayer
                ? Coop("Sync", "OnAbilityTarget", "System.Object", "System.Object", "System.Object", "System.Object", "System.Boolean", "System.Single")
                : Coop("Sync", "OnAbilityLocation", "System.Object", "System.Object", "System.Object", "System.Object")));
            log("3. hook in AbilityManager.ActivateAbility(" + string.Join(",", m.Parameters.Select(p => p.ParameterType.Name)) + ")");
        }

        // 4. gameplay RNG -> SyncRandom. Whole classes where randomness is gameplay; Player only where it picks a summon tile.
        var rngValue = Coop("SyncRandom", "Value");
        var rngRangeF = Coop("SyncRandom", "Range", "System.Single", "System.Single");
        var rngRangeI = Coop("SyncRandom", "Range", "System.Int32", "System.Int32");
        var wholeTypes = new HashSet<string> { "GameEffect", "StatsUtil", "ShadowrunAI", "FxManager", "TileGrid", "PlayerMotor", "TriggerRegion" };
        var onlyMethods = new Dictionary<string, HashSet<string>> { { "Player", new HashSet<string> { "MakeSlave" } } };
        int redirected = 0;
        IEnumerable<TypeDefinition> AllTypes(TypeDefinition t) { yield return t; foreach (var n in t.NestedTypes) foreach (var x in AllTypes(n)) yield return x; }
        foreach (var top in mod.Types)
        {
            bool whole = wholeTypes.Contains(top.Name) || (top.Name.StartsWith("AI") && top.Name != "AIEndTurn");
            onlyMethods.TryGetValue(top.Name, out var only);
            if (!whole && only == null) continue;
            foreach (var t in AllTypes(top))
                foreach (var m in t.Methods.Where(x => x.HasBody))
                {
                    if (!whole && !(only.Contains(m.Name) || t != top)) continue;      // nested closures of listed Player methods are included too
                    if (!whole && t != top && !t.Name.Contains("MakeSlave") && !m.DeclaringType.FullName.Contains("MakeSlave") && !m.DeclaringType.Name.StartsWith("<>c")) continue;
                    foreach (var ins in m.Body.Instructions)
                    {
                        if ((ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) || !(ins.Operand is MethodReference mr)) continue;
                        if (mr.DeclaringType.FullName != "UnityEngine.Random") continue;
                        if (mr.Name == "get_value") { ins.Operand = rngValue; redirected++; }
                        else if (mr.Name == "Range" && mr.Parameters.Count == 2)
                        {
                            string p0 = mr.Parameters[0].ParameterType.FullName;
                            if (p0 == "System.Single") { ins.Operand = rngRangeF; redirected++; }
                            else if (p0 == "System.Int32") { ins.Operand = rngRangeI; redirected++; }
                        }
                    }
                }
        }
        log("4. redirected " + redirected + " UnityEngine.Random calls to SyncRandom");

        string tmp = target + ".tmp";
        asm.Write(tmp);
        asm.Dispose(); coopAsm.Dispose();
        File.Copy(tmp, target, true);
        File.Delete(tmp);
        File.Copy(coop, Path.Combine(managed, Path.GetFileName(coop)), true);
        log("patched Assembly-CSharp.dll; CoopMod.dll deployed");

    }
}
