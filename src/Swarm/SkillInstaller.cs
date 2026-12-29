using System.Text;

namespace Swarm;

internal static class SkillInstaller
{
    private const string ResourceName = "Swarm.SKILL.md";
    private const string RelativeSkillPath = ".agents/skills/swarm/SKILL.md";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static (string? SkillPath, string Action) Install(bool skip, bool force)
    {
        if (skip)
        {
            return (null, "skipped");
        }

        var targetPath = Path.Combine(
            Directory.GetCurrentDirectory(),
            ".agents",
            "skills",
            "swarm",
            "SKILL.md");

        var existed = File.Exists(targetPath);
        if (existed && !force)
        {
            return (RelativeSkillPath, "exists");
        }

        var content = ReadEmbeddedSkill();
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(targetPath, content, Utf8NoBom);
        return (RelativeSkillPath, existed ? "updated" : "created");
    }

    private static string ReadEmbeddedSkill()
    {
        using var stream = typeof(SkillInstaller).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new SwarmException("missing_resource", $"Embedded resource '{ResourceName}' was not found.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
