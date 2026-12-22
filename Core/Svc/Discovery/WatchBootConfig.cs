using System.Globalization;
using R3Config.Mdl;
using YamlDotNet.RepresentationModel;

namespace R3Config.Svc.Discovery;

// The configuration of an analysis boot (R3-W). RPCS3's --config makes a boot
// use the built-in defaults plus that one file, never config.yml, the game's
// own custom config or its database entry (rpcs3 System.cpp, cfg_mode::
// config_override; VFS still comes from vfs.yml). So the file holds what RPCS3
// would have used, in RPCS3's own order - config.yml, then the game's custom
// config or, without one, its database entries - and only two changes: the PPU
// interpreter, which execution breakpoints need (GDB.cpp ppu_breakpoint), and
// the GDB server on loopback. Nothing of the user's is written: the file is
// R3Config's own and is passed on the command line of that one boot.
public static class WatchBootConfig
{
    public const string Interpreter = "Interpreter (static)";

    public static string Build(string? globalYaml, string? gameYaml, IReadOnlyList<RecSyncSetting> database, int gdbPort)
    {
        ArgumentNullException.ThrowIfNull(database);
        if (gdbPort is <= 1024 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(gdbPort), "The GDB port must be a user port.");
        }

        var root = new YamlMappingNode();
        Overlay(root, Root(globalYaml, "RPCS3 config.yml"));
        if (gameYaml is not null)
        {
            Overlay(root, Root(gameYaml, "RPCS3 custom config"));
        }
        else
        {
            foreach (var setting in database)
            {
                Set(root, setting.Section.Split('/'), setting.Key, new YamlScalarNode(setting.Value));
            }
        }

        Set(root, ["Core"], "PPU Decoder", new YamlScalarNode(Interpreter));
        Set(root, ["Miscellaneous"], "GDB Server", new YamlScalarNode(string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{gdbPort}")));
        // A paused boot would wait for a click in RPCS3's window.
        Set(root, ["Miscellaneous"], "Automatically start games after boot", new YamlScalarNode("true"));
        var stream = new YamlStream(new YamlDocument(root));
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        stream.Save(writer, assignAnchors: false);
        var text = writer.ToString();
        // RPCS3 reads one document; YamlDotNet ends it with "...".
        return text.EndsWith("...\r\n", StringComparison.Ordinal) || text.EndsWith("...\n", StringComparison.Ordinal)
            ? text[..text.LastIndexOf("...", StringComparison.Ordinal)]
            : text;
    }

    // Whether a config file says the PPU interpreter and the GDB server are on:
    // what a running analysis boot must have been started with.
    public static bool IsWatchConfig(string yaml, int gdbPort)
    {
        var root = Root(yaml, "analysis boot config");
        return Scalar(root, "Core", "PPU Decoder") == Interpreter &&
               Scalar(root, "Miscellaneous", "GDB Server") == string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{gdbPort}");
    }

    private static YamlMappingNode Root(string? text, string label)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new YamlMappingNode();
        }

        R3Bound.Check(text, R3Limits.CfgByte, label);
        var yaml = R3Bound.LoadYaml(text, label);
        return yaml.Documents.Count == 0 ? new YamlMappingNode()
            : yaml.Documents[0].RootNode as YamlMappingNode ?? throw new InvalidDataException($"{label} is not a mapping.");
    }

    // Later layers win key by key; nested sections merge, everything else is replaced.
    private static void Overlay(YamlMappingNode target, YamlMappingNode layer)
    {
        foreach (var (key, value) in layer.Children)
        {
            if (value is YamlMappingNode section && target.Children.TryGetValue(key, out var existing) && existing is YamlMappingNode into)
            {
                Overlay(into, section);
            }
            else
            {
                target.Children[key] = Copy(value);
            }
        }
    }

    private static YamlNode Copy(YamlNode node) => node switch
    {
        YamlMappingNode map => new YamlMappingNode(map.Children.Select(pair => new KeyValuePair<YamlNode, YamlNode>(Copy(pair.Key), Copy(pair.Value)))),
        YamlSequenceNode list => new YamlSequenceNode(list.Children.Select(Copy)),
        YamlScalarNode scalar => new YamlScalarNode(scalar.Value) { Style = scalar.Style },
        _ => new YamlScalarNode(string.Empty)
    };

    private static void Set(YamlMappingNode root, IEnumerable<string> path, string key, YamlNode value)
    {
        var node = root;
        foreach (var part in path.Where(part => part.Length > 0))
        {
            if (!node.Children.TryGetValue(new YamlScalarNode(part), out var child) || child is not YamlMappingNode next)
            {
                next = new YamlMappingNode();
                node.Children[new YamlScalarNode(part)] = next;
            }

            node = next;
        }

        node.Children[new YamlScalarNode(key)] = value;
    }

    private static string? Scalar(YamlMappingNode root, string section, string key) =>
        root.Children.TryGetValue(new YamlScalarNode(section), out var node) && node is YamlMappingNode map &&
        map.Children.TryGetValue(new YamlScalarNode(key), out var value) && value is YamlScalarNode scalar
            ? scalar.Value
            : null;
}
