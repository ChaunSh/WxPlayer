using System.Text.Json;

namespace NewPlayer.Services;

// Stream UTF-8 in bounded chunks. Only replace a good snapshot after the writer closes.
internal static class JsonFile
{
    public static T? Read<T>(string path, JsonSerializerOptions? options = null)
    {
        using var input = File.OpenRead(path);
        return JsonSerializer.Deserialize<T>(input, options);
    }

    public static void Write<T>(string path, T value, JsonSerializerOptions? options = null)
    {
        string temp = path + "." + Path.GetRandomFileName();
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, value, options);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch { }
            throw;
        }
    }
}
