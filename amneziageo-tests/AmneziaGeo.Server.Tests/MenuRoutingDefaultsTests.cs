namespace AmneziaGeo.Server.Tests;

public sealed class MenuRoutingDefaultsTests
{
    [Theory]
    [InlineData("vpn", true)]
    [InlineData("amnezia", true)]
    [InlineData("proxy", false)]
    [InlineData("updates", false)]
    [InlineData("vpn proxy", true)]
    [InlineData("vpn updates", true)]
    [InlineData("proxy updates", false)]
    [InlineData("vpn proxy updates", true)]
    [InlineData("vpn,proxy,updates", true)]
    [InlineData("all", true)]
    public async Task OnlyInstallationsWithVpnOfferTheDefaults(string components, bool asks)
    {
        var linux = OperatingSystem.IsLinux();
        Skip.IfNot(linux);
        var input = asks ? "y\n" : string.Empty;
        var command = $"given[components]='{components}'; ask_routing_defaults; printf 'answer=%s\\n' \"${{given[routing_defaults]:-absent}}\"";
        var (code, told, error) = await MenuQuestionsTests.RunAsync(command, input).ConfigureAwait(false);
        var offered = told.Contains("Add default routing lists and presets", StringComparison.Ordinal);
        var expected = asks ? "answer=yes\n" : "answer=absent\n";

        Assert.Equal(0, code);
        Assert.Empty(error);
        Assert.Equal(asks, offered);
        Assert.EndsWith(expected, told);
    }

    [Theory]
    [InlineData("yes", true)]
    [InlineData("no", false)]
    public async Task SavedAnswersSurviveAResumeWithoutBeingAskedAgain(string answer, bool restores)
    {
        var linux = OperatingSystem.IsLinux();
        Skip.IfNot(linux);
        using var folder = new MenuDockerTests.Folder();
        var saved = $"components=amnezia updates\nrouting_defaults={answer}\n";
        var answers = folder.Write("answers", saved);
        var command = $"answers_file='{answers}'; load_answers \"$answers_file\"; keep_answers; unset given; declare -A given; load_answers \"$answers_file\"; " +
            "yes_no() { echo unexpected-question >&2; return 2; }; cli() { echo called:$*; }; ask_routing_defaults; install_routing_defaults";
        var (code, told, error) = await MenuQuestionsTests.RunAsync(command, string.Empty).ConfigureAwait(false);
        var expected = $"apps? {answer}\n";
        var restored = told.Contains("called:routing defaults", StringComparison.Ordinal);

        Assert.Equal(0, code);
        Assert.Empty(error);
        Assert.Contains(expected, told, StringComparison.Ordinal);
        Assert.Equal(restores, restored);
    }

    [Theory]
    [InlineData("proxy")]
    [InlineData("updates")]
    public async Task AnOldAffirmativeAnswerDoesNotSeedAComponentThatIsNowAbsent(string components)
    {
        Skip.IfNot(OperatingSystem.IsLinux());
        var (code, told, _) = await MenuQuestionsTests.RunAsync(
            $"given[components]='{components}'; given[routing_defaults]=yes; cli() {{ echo called; }}; install_routing_defaults", "").ConfigureAwait(false);

        Assert.Equal(0, code);
        Assert.Empty(told);
    }

    [Fact]
    public async Task AFailedRestoreStopsTheInstallationStep()
    {
        Skip.IfNot(OperatingSystem.IsLinux());
        var (code, _, _) = await MenuQuestionsTests.RunAsync(
            "given[components]=amnezia; given[routing_defaults]=yes; cli() { return 17; }; install_routing_defaults", "").ConfigureAwait(false);

        Assert.Equal(1, code);
    }

    [Theory]
    [InlineData("panel", true)]
    [InlineData("updates", false)]
    public async Task LegacyInstallationRolesKeepTheirComponentMeaning(string role, bool asks)
    {
        var linux = OperatingSystem.IsLinux();
        Skip.IfNot(linux);
        var input = asks ? "y\n" : string.Empty;
        var command = $"given[role]={role}; ask_routing_defaults";
        var (code, told, error) = await MenuQuestionsTests.RunAsync(command, input).ConfigureAwait(false);
        var offered = told.Contains("Add default routing lists", StringComparison.Ordinal);

        Assert.Equal(0, code);
        Assert.Empty(error);
        Assert.Equal(asks, offered);
    }
}
