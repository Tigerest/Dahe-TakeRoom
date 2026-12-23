using System.Text.Json;

namespace TakeRoom;

internal static class SkillPackage
{
    public const string Name="dahe-takeroom";
    internal static string Home {
        get {
            var home=Environment.GetEnvironmentVariable("CODEX_HOME");
            if(string.IsNullOrWhiteSpace(home))
                home=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex");
            if(!Path.IsPathFullyQualified(home)) throw new IOException("CODEX_HOME 需要使用绝对路径。");
            return Path.GetFullPath(home);
        }
    }
    internal static string Target(string home) => Path.Combine(home,"skills",Name);

    // Only these packaged resources are written. Never enumerate the user's library for installation.
    internal static readonly string[] Files={
        "SKILL.md","agents/openai.yaml","references/lyrics.md","references/production.md",
        "scripts/studio.py","scripts/mix.py"
    };
    internal static string? Install(string home,string library)
    {
        string target=Target(home);
        if(File.Exists(target) || Directory.Exists(target) && File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("同名目标是文件或链接，未修改。请先检查 "+target);
        var assembly=typeof(SkillPackage).Assembly;
        var resources=assembly.GetManifestResourceNames().ToDictionary(n=>n.Replace('\\','/'));
        string stamp=DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N")[..10];
        string staging=Path.Combine(home,".dahe-install-"+stamp);
        string? backup=null;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.CreateDirectory(staging);
        try {
            foreach(var name in Files) {
                if(!resources.TryGetValue("skill/skills/"+Name+"/"+name,out var key))
                    throw new IOException("内置 Skill 不完整，缺少 "+name);
                string destination=Path.Combine(staging,name);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using var input=assembly.GetManifestResourceStream(key)!;
                using var output=new FileStream(destination,FileMode.CreateNew,FileAccess.Write);
                input.CopyTo(output);
                if(output.Length==0) throw new IOException("Skill 文件为空。");
            }
            File.WriteAllText(Path.Combine(staging,"library.json"),
                JsonSerializer.Serialize(new {root=Path.GetFullPath(library)},Library.Json));
            if(Directory.Exists(target)) {
                backup=Path.Combine(home,"skill-backups",Name+"-"+stamp);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                Directory.Move(target,backup);
            }
            try { Directory.Move(staging,target); }
            catch {
                if(backup!=null && !Directory.Exists(target)) Directory.Move(backup,target);
                throw;
            }
            return backup;
        }
        finally {
            if(Directory.Exists(staging)) {
                try { Directory.Delete(staging,true); } catch(IOException) {} catch(UnauthorizedAccessException) {}
            }
        }
    }
}
