namespace PoRepoLineTracker.Api.Features.Repositories;

/// <summary>
/// One-time upgrades, run at startup, for changes to the default file types or to the counting
/// rules made after users already saved their own list.
///
/// <list type="bullet">
/// <item>v1 (2026-11-05): C and C++, for Unreal projects.</item>
/// <item>v2 (2026-11-30): shaders and Unity UI Toolkit files added, .csproj removed (project
/// configuration, not code), and the counting rules corrected: hand-written files named
/// *Bootstrap*/*AssemblyInfo* and folders named Debug/Release counted again, bundled and
/// licence-bannered vendor files, marketplace plugins and Unity package samples left out.</item>
/// <item>v3 (2026-11-30): rules only. Strings spanning lines are tracked, and Python docstrings
/// count as comments.</item>
/// </list>
///
/// <para>For every user who tracks repositories: pending steps are applied to their saved list
/// once (a stored version marker, so a type they later add or remove is left as they set it),
/// then every repository they track gets a full re-analysis, since its stored history was
/// counted under the old rules.</para>
///
/// <para>Best-effort and idempotent: a failure is logged and the next start tries again, since
/// the marker is only written for users whose list was upgraded.</para>
/// </summary>
internal static class DefaultsUpgrade
{
    internal static readonly IReadOnlyList<DefaultsStep> Steps =
    [
        new(1, [".cpp", ".h", ".hpp", ".cc", ".cxx", ".inl", ".c"], []),
        new(2, [".shader", ".hlsl", ".cginc", ".compute", ".usf", ".ush", ".uss", ".uxml"], [".csproj"]),
        new(3, [], []),
    ];

    internal static async Task RunAsync(IServiceProvider services, AnalysisQueue queue, ILogger logger)
    {
        var data = services.GetRequiredService<IRepositoryDataService>();
        var preferences = services.GetRequiredService<IUserPreferencesService>();

        var upgradedUsers = 0;
        var queued = 0;
        foreach (var userRepositories in (await data.GetEveryRepositoryAsync()).GroupBy(r => r.UserId))
        {
            if (!await preferences.UpgradeDefaultsAsync(userRepositories.Key, Steps))
                continue;
            upgradedUsers++;

            foreach (var repository in userRepositories)
            {
                // Every pending step since v2 changed the counting rules themselves, so every
                // repository's stored history is stale, cloned or not: the analysis clones a
                // missing repository first and clears the old history only once that succeeds.
                // ponytail: when a later step only adds types, re-analyse just the repositories
                // holding them (v1 did, with GitClient.TrackedFiles) for users already past v2.
                if (await queue.EnqueueReanalysisAsync(repository, data))
                    queued++;
            }
        }

        if (upgradedUsers > 0)
            logger.LogInformation("Defaults v{Version}: upgraded {Users} users' lists, queued {Queued} re-analyses",
                Steps[^1].Version, upgradedUsers, queued);
    }
}
