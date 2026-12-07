namespace PoRepoLineTracker.Shared.Domain;

/// <summary>
/// Represents user-specific preferences for repository analysis.
/// </summary>
public record UserPreferences
{
    /// <summary>
    /// User ID this preference belongs to.
    /// </summary>
    public UserId UserId { get; init; }

    /// <summary>
    /// File extensions to include in line count calculations.
    /// Example: [".cs", ".razor", ".js", ".ts"]
    /// </summary>
    public List<string> FileExtensions { get; init; } = DefaultFileExtensions;

    /// <summary>
    /// Custom glob patterns to ignore during repository analysis (e.g. "**/migrations/**", "**/*.g.cs").
    /// </summary>
    public List<string> CustomIgnoreGlobs { get; init; } = [];

    /// <summary>
    /// Default file extensions for new users.
    /// Tuned for a typical Blazor WebAssembly + .NET API codebase:
    ///   .NET (server + Razor) + modern JS/TS frontend tooling + Python.
    /// Excludes generated/lock/config files on purpose (see FileIgnoreFilter).
    /// </summary>
    public static List<string> DefaultFileExtensions =>
    [
        // .NET server / Razor. Not .csproj: a project file is build configuration, and it was
        // counted as code until defaults v2 (DefaultsUpgrade) took it out.
        ".cs", ".razor", ".cshtml", ".xaml",
        // Modern JS/TS frontend
        ".js", ".jsx", ".ts", ".tsx", ".mjs", ".cjs",
        // Web markup & styling
        ".html", ".css", ".scss", ".less",
        // Python
        ".py",
        // C and C++ (Unreal Engine projects; see FileIgnoreFilter for the folders it skips)
        ".cpp", ".h", ".hpp", ".cc", ".cxx", ".inl", ".c",
        // Shaders and UI markup (Unity ShaderLab/HLSL and UI Toolkit, Unreal .usf/.ush)
        ".shader", ".hlsl", ".cginc", ".compute", ".usf", ".ush", ".uss", ".uxml"
    ];

    /// <summary>
    /// Whether a line holding nothing but braces and closing punctuation (<c>}</c>, <c>});</c>)
    /// counts as code. Always true for stored preferences: it is the convention cloc and tokei
    /// follow, and the user-facing switch was removed. Settable only so tests can exercise the
    /// counter's other mode.
    /// </summary>
    public bool CountBraceOnlyLines { get; init; } = true;

    /// <summary>
    /// When the preferences were last updated.
    /// </summary>
    public DateTime LastUpdated { get; init; } = DateTime.UtcNow;
}
