using System.Text.Json.Serialization;

namespace TakeRoom;

// Every removed row stays recoverable in this song's catalogue. External links
// have metadata only. No audio outside the managed folders is moved.
public sealed record DeletedAudio(Guid Id, DateTimeOffset When, string Name, string Key,
    AudioGroup Group, bool Starred, Link[]? Links)
{
    [JsonIgnore] public string Type => Group switch {
        AudioGroup.Take => "录音", AudioGroup.Reference => "原唱",
        _ => Links==null ? "成品" : "成品引用"
    };
}

public sealed partial class Song
{
    public List<DeletedAudio> Deleted { get; set; } = new();
    [JsonIgnore] public string Trash => Path.Combine(Folder, "回收站");
    static bool Same(string? x,string? y) => string.Equals(x,y,StringComparison.OrdinalIgnoreCase);

    public string VersionPath(string target,string fileName)
    {
        // Keep names reserved while in the bin. In particular, a different reference
        // must not inherit the deleted file's tempo, lyric timings or favourite.
        var reserved = Deleted.Where(x=>x.Links==null).Select(x=>x.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Library.Unique(target,fileName,reserved:path=>reserved.Contains(Path.GetRelativePath(Folder,path)));
    }

    static void NoRedirect(string path)
    {
        try {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint)!=0)
                throw new IOException("路径包含链接，未移动文件。请在文件夹中检查。");
        }
        catch(FileNotFoundException) { }
        catch(DirectoryNotFoundException) { }
    }

    // Limit the operation to a direct child of the expected media directory.
    // Never trust relative paths from a modified song catalogue for a file move.
    (string Original,string Stored) Locations(DeletedAudio entry)
    {
        string file=Resolve(entry.Key);
        bool take=entry.Group==AudioGroup.Take;
        string original=take ? Path.GetDirectoryName(file)! : file;
        string parent=entry.Group switch {
            AudioGroup.Take => Sessions,
            AudioGroup.Master => Masters,
            AudioGroup.Reference => References,
            _ => throw new IOException("无法识别试听分类。")
        };
        if(!Same(Path.GetRelativePath(Folder,file),entry.Key) ||
           !Same(Path.GetDirectoryName(original),parent) || entry.Key.Contains(':') ||
           (take ? !Same(Path.GetFileName(file),"原始人声.wav") : !Library.IsAudio(file)))
            throw new IOException("无法确认文件位置，未移动文件。");
        foreach(string? songAudio in new[] { MusicFile, Source })
        {
            if(string.IsNullOrWhiteSpace(songAudio)) continue;
            var resolved=Resolve(songAudio);
            if(Same(original,resolved) || (take && resolved.StartsWith(original+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)))
                throw new IOException("此项包含伴奏或伴奏来源，不能移动。");
        }
        string slot=Path.Combine(Trash,entry.Id.ToString("N"));
        string stored=Path.Combine(slot,Path.GetFileName(original));
        foreach(string path in new[] { Folder, parent, file, original, Trash, slot, stored }) NoRedirect(path);
        if(take) NoRedirect(Path.Combine(stored,"原始人声.wav"));
        return (original,stored);
    }

    static void Move(string from,string to,bool directory)
    {
        if(File.Exists(to)||Directory.Exists(to))
            throw new IOException("目标已有同名项目，未覆盖文件。请先检查歌曲文件夹。");
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        if(directory) Directory.Move(from,to);
        else File.Move(from,to);
    }

    public void Remove(Item item)
    {
        if(!Same(item.Path,Resolve(item.Key))) throw new IOException("试听列表已变化，请刷新后重试。");
        Link[]? links=item.IsLink ? Mixes.Where(x=>Same(Resolve(x.File),item.Path)).ToArray() : null;
        if(links is { Length:0 }) throw new IOException("找不到引用，请刷新试听列表。");
        Change(new DeletedAudio(Guid.NewGuid(),DateTimeOffset.Now,item.Name,item.Key,item.Group,
            Favorites.Any(x=>Same(x,item.Key)),links),false);
    }

    public void Restore(DeletedAudio entry)
    {
        if(!Deleted.Contains(entry)) throw new IOException("请重新打开回收站。");
        Change(entry,true);
    }

    void Change(DeletedAudio entry,bool restore)
    {
        var oldFavorites=Favorites;
        var oldMixes=Mixes;
        var oldDeleted=Deleted;
        bool take=entry.Group==AudioGroup.Take;
        (string From,string To)? moved=null;
        try
        {
            if(entry.Links is { } links)
            {
                string path=Resolve(entry.Key);
                if(restore && !File.Exists(path))
                    throw new IOException("引用的外部文件不存在，请先将它放回原处。");
                Mixes=Mixes.Where(x=>!Same(Resolve(x.File),path)).ToList();
                if(restore) Mixes.AddRange(links);
            }
            else
            {
                var (original,stored)=Locations(entry);
                string from=restore ? stored : original, to=restore ? original : stored;
                if(!File.Exists(take ? Path.Combine(from,"原始人声.wav") : from))
                    throw new IOException("找不到音频，请检查文件夹或刷新歌曲。");
                Move(from,to,take);
                moved=(from,to);
            }
            Favorites=Favorites.Where(x=>!Same(x,entry.Key)).ToList();
            if(restore && entry.Starred) Favorites.Add(entry.Key);
            Deleted=restore ? Deleted.Where(x=>x!=entry).ToList() : Deleted.Prepend(entry).ToList();
            Save();
        }
        catch
        {
            Favorites=oldFavorites;
            Mixes=oldMixes;
            Deleted=oldDeleted;
            if(moved is { } m) Move(m.To,m.From,take);
            throw;
        }
        finally
        {
            // The slot is generated by the application. Remove it only if empty.
            if(moved is { } m && (restore || Deleted==oldDeleted))
            {
                string slot=Path.GetDirectoryName(restore?m.From:m.To)!;
                try { Directory.Delete(slot,false); }
                catch(IOException) { }
                catch(UnauthorizedAccessException) { }
            }
        }
    }
}
