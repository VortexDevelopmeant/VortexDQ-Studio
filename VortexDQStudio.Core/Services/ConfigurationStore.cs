using System.Text.Json;
using VortexDQStudio.Models;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace VortexDQStudio.Services;

public sealed class ConfigurationStore
{
    private readonly string _path;

    public ConfigurationStore(string path)
    {
        _path = System.IO.Path.GetFullPath(path);
    }

    public string Path => _path;

    public StudioConfiguration Load()
    {
        if (!File.Exists(_path))
        {
            var bundledPath = System.IO.Path.Combine(AppContext.BaseDirectory, "config.json");
            if (!File.Exists(bundledPath))
            {
                throw new FileNotFoundException("The bundled VortexDQ configuration file is missing.", bundledPath);
            }

            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
            File.Copy(bundledPath, _path);
        }

        var contents = File.ReadAllText(_path);
        StudioConfiguration? configuration;
        if (System.IO.Path.GetExtension(_path).Equals(".yaml", StringComparison.OrdinalIgnoreCase)
            || System.IO.Path.GetExtension(_path).Equals(".yml", StringComparison.OrdinalIgnoreCase))
        {
            var deserializer = new DeserializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .Build();
            configuration = deserializer.Deserialize<StudioConfiguration>(contents);
        }
        else
        {
            configuration = JsonSerializer.Deserialize<StudioConfiguration>(
                contents,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }

        if (configuration is null)
        {
            throw new InvalidDataException($"Configuration file '{_path}' is empty.");
        }

        var previousVersion = configuration.PerformanceProfileVersion;
        var migrated = configuration.MigratePerformanceDefaults();
        configuration.Validate();
        if (migrated)
        {
            // Keep the pre-migration file once, so a migration can always be undone by hand.
            var backup = $"{_path}.v{previousVersion}.bak";
            if (!File.Exists(backup))
            {
                File.Copy(_path, backup);
            }

            Save(configuration);
        }

        return configuration;
    }

    public void Save(StudioConfiguration configuration)
    {
        configuration.Validate();
        var extension = System.IO.Path.GetExtension(_path);
        var contents = extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".yml", StringComparison.OrdinalIgnoreCase)
            ? new SerializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .Build()
                .Serialize(configuration)
            : JsonSerializer.Serialize(configuration, new JsonSerializerOptions { WriteIndented = true });

        var directory = System.IO.Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = System.IO.Path.Combine(directory, $"{System.IO.Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryPath, contents);
            File.Move(temporaryPath, _path, overwrite: true);
        }
        catch
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }

            throw;
        }
    }
}
