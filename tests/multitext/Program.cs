using System;
using ShadowrunCoop;

// dotnet run --project tests/multitext   (exit code 1 if anything is off)
var two = new[] { "Rook", "Vex" }; var three = new[] { "Rook", "Vex", "Ash" };
int fails = 0;
void Check(string input, string expected, string[] names = null, bool listener = true, bool speaker = false)
{
    string got = MultiText.Rewrite(input, names ?? two, listener, speaker);
    if (got != expected) { fails++; Console.WriteLine("FAIL\n  in:   " + input + "\n  want: " + expected + "\n  got:  " + got); }
    else Console.WriteLine("ok   " + got);
}
Check("Hey $(l.name), what brings you here?", "Hey Rook and Vex, what brings you here?");
Check("$(l.name) wants a job, and $(l.he) looks like $(l.guy) who can handle it.", "Rook and Vex want a job, and they look like chummers who can handle it.");
Check("$+(l.he) is sharp. $(l.he)'s been around. $(l.he) doesn't talk much.", "They are sharp. they've been around. they don't talk much.");
Check("Take $(l.his) advice, $(l.him) too.", "Take their advice, them too.", three);
Check("Hey $(l.name)", "Hey Rook, Vex and Ash", three);
Check("$++(l.sir)!", "CHUMMERS!");
Check("A $(l.guy) walks in.", "Chummers walks in.");
Check("$(s.name) says hi to $(l.name)", "$(s.name) says hi to Rook and Vex");
Check("$(l.name) hello", "$(l.name) hello", two, false, false);   // listener is an npc: untouched
Check("Hey $(l.name)", "Hey $(l.name)", new[] { "Solo" });            // one player: untouched
Check("a $(l.race) with $(l.sex)", "a $(l.race) with $(l.sex)");    // tokens we dont rewrite stay for the game
Console.WriteLine(fails == 0 ? "all good" : fails + " failed");
return fails == 0 ? 0 : 1;
