using System.Text;
using RecompOne.Runtime.Cdrom;
using var fs = CueFs.Open(Path.GetFullPath(args[0]));
var cnf = Encoding.ASCII.GetString(fs.ReadFile("SYSTEM.CNF"));
var line = cnf.Split('\n').First(l => l.TrimStart().StartsWith("BOOT"));
var name = line.Substring(line.LastIndexOf('\\') + 1).Trim().Split(';')[0];
var data = fs.ReadFile(name);
File.WriteAllBytes(Path.Combine(args[1], name), data);
Console.WriteLine($"{name} {data.Length}");
