using RecompOne.Runtime.Cdrom;
using var fs = CueFs.Open(Path.GetFullPath(args[0]));
for (int lid = 0; lid < 64; lid++)
{
    string n = $"S000000{lid:X}.NSF".Substring(0, 0) + $"S00000{lid:X2}.NSF";
    string? f = fs.FindFile(n);
    uint size = 0; int lba = 0;
    if (f != null) fs.Locate(f, out lba, out size);
    Console.WriteLine($"{lid} {n} {(f ?? "-")} {size}");
}
