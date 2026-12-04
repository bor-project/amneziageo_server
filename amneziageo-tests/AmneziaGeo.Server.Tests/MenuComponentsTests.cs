namespace AmneziaGeo.Server.Tests;

public sealed class MenuComponentsTests
{
    private const string Install =
        "role() { printf panel; }; kind() { printf package; }; need_docker() { :; }; " +
        "component_kind() { printf none; }; components_apply() { printf 'install %s\n' \"$*\"; }; " +
        "release_arch() { printf x64; }; given[license]=yes; given[go]=yes; ";

    [Theory]
    [InlineData("updates", "updates")]
    [InlineData("subscriptions", "subscriptions")]
    [InlineData("configs", "configs")]
    [InlineData("subscriptions,updates", "updates subscriptions")]
    [InlineData("configs,updates", "updates configs")]
    [InlineData("configs,subscriptions", "subscriptions configs")]
    [InlineData("configs,subscriptions,updates", "updates subscriptions configs")]
    [InlineData("all", "updates subscriptions configs")]
    public async Task InstallsEachSelectionInBothModes(string selection, string roles)
    {
        Skip.IfNot(OperatingSystem.IsLinux());

        foreach (var mode in new[] { "package", "docker" })
        {
            var (exit, told, _) = await MenuQuestionsTests.RunAsync(
                Install + $"given[role]=components; given[components]='{selection}'; given[kind]={mode}; install_host_run",
                string.Empty).ConfigureAwait(false);

            Assert.Equal(0, exit);
            Assert.Contains($"install {mode} stable {roles}\n", told, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task FullInstallationSelectsAllRoles()
    {
        Skip.IfNot(OperatingSystem.IsLinux());

        var (exit, told, _) = await MenuQuestionsTests.RunAsync(
            Install + "given[role]=full; given[components]=configs; install_host_run",
            string.Empty).ConfigureAwait(false);

        Assert.Equal(0, exit);
        Assert.Contains("install package stable updates subscriptions configs\n", told, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SelectionRequiresAnExplicitSet()
    {
        Skip.IfNot(OperatingSystem.IsLinux());

        var (exit, told, _) = await MenuQuestionsTests.RunAsync(
            Install + "given[role]=components; install_host_run",
            string.Empty).ConfigureAwait(false);

        Assert.Equal(1, exit);
        Assert.DoesNotContain("install package stable", told, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OlderPanelMenuCannotReplaceComponentManagement()
    {
        Skip.IfNot(OperatingSystem.IsLinux());

        var (exit, told, _) = await MenuQuestionsTests.RunAsync(
            "self=$(mktemp); trap 'rm -f -- \"$self\"' EXIT; " +
            "printf '#!/bin/bash\\ncomponents_main() { :; }\\n' > \"$self\"; " +
            "kind() { printf docker; }; release_menu() { printf '#!/bin/bash\\n'; }; " +
            "refresh_self; grep -Fx 'components_main() { :; }' \"$self\"",
            string.Empty).ConfigureAwait(false);

        Assert.Equal(0, exit);
        Assert.Contains("components_main() { :; }", told, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("updates,updates")]
    [InlineData("unknown")]
    [InlineData("updates,")]
    [InlineData("updates,,configs")]
    [InlineData("all,configs")]
    public async Task RejectsInvalidSelectionBeforeApplying(string selection)
    {
        Skip.IfNot(OperatingSystem.IsLinux());

        var (exit, told, _) = await MenuQuestionsTests.RunAsync(
            Install + $"given[role]=components; given[components]='{selection}'; install_host_run",
            string.Empty).ConfigureAwait(false);

        Assert.Equal(1, exit);
        Assert.DoesNotContain("install package stable", told, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("package", 0, "install package stable subscriptions configs")]
    [InlineData("docker", 1, "updates is already installed as docker")]
    public async Task PreservesInstalledRolesAndRejectsReplacingTheirBackend(string installed, int expected, string line)
    {
        Skip.IfNot(OperatingSystem.IsLinux());

        var (exit, told, said) = await MenuQuestionsTests.RunAsync(
            Install + $"component_kind() {{ if [ \"$1\" = updates ]; then printf {installed}; else printf none; fi; }}; " +
            "given[role]=full; install_host_run",
            string.Empty).ConfigureAwait(false);

        Assert.Equal(expected, exit);
        Assert.Contains(line, told + said, StringComparison.Ordinal);
        Assert.DoesNotContain("install package stable updates", told, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsInstalledRunningAndStoppedRolesAndMissingRoles()
    {
        Skip.IfNot(OperatingSystem.IsLinux());

        var (exit, told, _) = await MenuQuestionsTests.RunAsync(
            "updates_kind() { printf none; }; " +
            "component_kind() { if [ \"$1\" = subscriptions ]; then printf package; else printf docker; fi; }; " +
            "systemctl() { [ \"$1\" = is-active ] && [ \"$3\" = amneziageo-subscriptions ]; }; " +
            "docker() { [ \"$2\" = -f ] && [[ \"$3\" = *RestartPolicy* ]] && printf no; }; " +
            "components_main status --json",
            string.Empty).ConfigureAwait(false);

        Assert.Equal(0, exit);
        Assert.Equal(
            "{\"updates\":{\"installed\":false,\"kind\":\"none\",\"state\":\"not installed\",\"autostart\":false}," +
            "\"subscriptions\":{\"installed\":true,\"kind\":\"package\",\"state\":\"running\",\"autostart\":false}," +
            "\"configs\":{\"installed\":true,\"kind\":\"docker\",\"state\":\"stopped\",\"autostart\":false}}\n",
            told);
    }
}
