public class ForkDetectorTests
{
    [Test]
    public async Task NoGitRepo_ShouldNotSkip()
    {
        using var temp = new TempDirectory();
        var solutionPath = Path.Combine(temp, "test.sln");

        await Assert.That(ForkDetector.ShouldSkip(temp, solutionPath)).IsFalse();
    }

    [Test]
    public async Task NotAFork_ShouldNotSkip()
    {
        using var temp = new TempDirectory();
        var repoDir = Path.Combine(temp, "repo");
        CreateGitConfig(
            repoDir,
            """
            [core]
                repositoryformatversion = 0
            [remote "origin"]
                url = https://github.com/user/repo.git
                fetch = +refs/heads/*:refs/remotes/origin/*
            """);

        var solutionPath = Path.Combine(repoDir, "test.sln");

        await Assert.That(ForkDetector.ShouldSkip(temp, solutionPath)).IsFalse();
    }

    [Test]
    public async Task Fork_DiscoveredViaScanning_ShouldSkip()
    {
        using var temp = new TempDirectory();
        var repoDir = Path.Combine(temp, "forked-repo");
        CreateGitConfig(
            repoDir,
            """
            [core]
                repositoryformatversion = 0
            [remote "origin"]
                url = https://github.com/myuser/repo.git
                fetch = +refs/heads/*:refs/remotes/origin/*
            [remote "upstream"]
                url = https://github.com/original/repo.git
                fetch = +refs/heads/*:refs/remotes/upstream/*
            """);

        var solutionPath = Path.Combine(repoDir, "test.sln");

        // Target is the parent directory, fork was discovered via scanning
        await Assert.That(ForkDetector.ShouldSkip(temp, solutionPath)).IsTrue();
    }

    [Test]
    public async Task Fork_ExplicitlyTargeted_ShouldNotSkip()
    {
        using var temp = new TempDirectory();
        var repoDir = Path.Combine(temp, "forked-repo");
        CreateGitConfig(
            repoDir,
            """
            [core]
                repositoryformatversion = 0
            [remote "origin"]
                url = https://github.com/myuser/repo.git
                fetch = +refs/heads/*:refs/remotes/origin/*
            [remote "upstream"]
                url = https://github.com/original/repo.git
                fetch = +refs/heads/*:refs/remotes/upstream/*
            """);

        var solutionPath = Path.Combine(repoDir, "test.sln");

        // Target is the repo root itself, fork is explicitly targeted
        await Assert.That(ForkDetector.ShouldSkip(repoDir, solutionPath)).IsFalse();
    }

    [Test]
    public async Task Fork_ExplicitlyTargeted_AlwaysSkip_ShouldSkip()
    {
        using var temp = new TempDirectory();
        var repoDir = Path.Combine(temp, "forked-repo");
        CreateGitConfig(
            repoDir,
            """
            [remote "origin"]
                url = https://github.com/myuser/repo.git
            [remote "upstream"]
                url = https://github.com/original/repo.git
            """);

        var solutionPath = Path.Combine(repoDir, "test.sln");

        await Assert.That(ForkDetector.ShouldSkip(repoDir, solutionPath, alwaysSkip: true)).IsTrue();
    }

    [Test]
    public async Task NotFork_AlwaysSkip_ShouldNotSkip()
    {
        using var temp = new TempDirectory();
        var repoDir = Path.Combine(temp, "repo");
        CreateGitConfig(
            repoDir,
            """
            [remote "origin"]
                url = https://github.com/myuser/repo.git
            """);

        var solutionPath = Path.Combine(repoDir, "test.sln");

        await Assert.That(ForkDetector.ShouldSkip(repoDir, solutionPath, alwaysSkip: true)).IsFalse();
    }

    [Test]
    public async Task Fork_TargetInsideRepo_ShouldNotSkip()
    {
        using var temp = new TempDirectory();
        var repoDir = Path.Combine(temp, "forked-repo");
        var srcDir = Path.Combine(repoDir, "src");
        Directory.CreateDirectory(srcDir);
        CreateGitConfig(
            repoDir,
            """
            [core]
                repositoryformatversion = 0
            [remote "origin"]
                url = https://github.com/myuser/repo.git
                fetch = +refs/heads/*:refs/remotes/origin/*
            [remote "upstream"]
                url = https://github.com/original/repo.git
                fetch = +refs/heads/*:refs/remotes/upstream/*
            """);

        var solutionPath = Path.Combine(srcDir, "test.sln");

        // Target is inside the repo, fork is explicitly targeted
        await Assert.That(ForkDetector.ShouldSkip(srcDir, solutionPath)).IsFalse();
    }

    [Test]
    public async Task Fork_NoGitConfig_ShouldNotSkip()
    {
        using var temp = new TempDirectory();
        var repoDir = Path.Combine(temp, "repo");
        var gitDir = Path.Combine(repoDir, ".git");
        Directory.CreateDirectory(gitDir);
        // No config file inside .git

        var solutionPath = Path.Combine(repoDir, "test.sln");

        await Assert.That(ForkDetector.ShouldSkip(temp, solutionPath)).IsFalse();
    }

    [Test]
    public async Task SolutionInSubdirectory_Fork_ShouldSkip()
    {
        using var temp = new TempDirectory();
        var repoDir = Path.Combine(temp, "forked-repo");
        var srcDir = Path.Combine(repoDir, "src", "MyProject");
        Directory.CreateDirectory(srcDir);
        CreateGitConfig(
            repoDir,
            """
            [core]
                repositoryformatversion = 0
            [remote "origin"]
                url = https://github.com/myuser/repo.git
            [remote "upstream"]
                url = https://github.com/original/repo.git
            """);

        var solutionPath = Path.Combine(srcDir, "test.sln");

        // Target is above the git root, fork discovered via scanning
        await Assert.That(ForkDetector.ShouldSkip(temp, solutionPath)).IsTrue();
    }

    [Test]
    public async Task SubmoduleOfFork_DiscoveredViaScanning_ShouldSkip()
    {
        using var temp = new TempDirectory();
        var forkDir = Path.Combine(temp, "forked-repo");
        CreateGitConfig(forkDir, forkConfig);
        var submoduleDir = CreateSubmodule(forkDir, notForkConfig);

        var solutionPath = Path.Combine(submoduleDir, "test.sln");

        await Assert.That(ForkDetector.ShouldSkip(temp, solutionPath)).IsTrue();
    }

    [Test]
    public async Task SubmoduleOfFork_ForkTargeted_ShouldNotSkip()
    {
        using var temp = new TempDirectory();
        var forkDir = Path.Combine(temp, "forked-repo");
        CreateGitConfig(forkDir, forkConfig);
        var submoduleDir = CreateSubmodule(forkDir, notForkConfig);

        var solutionPath = Path.Combine(submoduleDir, "test.sln");

        await Assert.That(ForkDetector.ShouldSkip(forkDir, solutionPath)).IsFalse();
    }

    [Test]
    public async Task SubmoduleOfFork_SubmoduleTargeted_ShouldNotSkip()
    {
        using var temp = new TempDirectory();
        var forkDir = Path.Combine(temp, "forked-repo");
        CreateGitConfig(forkDir, forkConfig);
        var submoduleDir = CreateSubmodule(forkDir, notForkConfig);

        var solutionPath = Path.Combine(submoduleDir, "test.sln");

        await Assert.That(ForkDetector.ShouldSkip(submoduleDir, solutionPath)).IsFalse();
    }

    [Test]
    public async Task SubmoduleOfFork_ForkTargeted_AlwaysSkip_ShouldSkip()
    {
        using var temp = new TempDirectory();
        var forkDir = Path.Combine(temp, "forked-repo");
        CreateGitConfig(forkDir, forkConfig);
        var submoduleDir = CreateSubmodule(forkDir, notForkConfig);

        var solutionPath = Path.Combine(submoduleDir, "test.sln");

        await Assert.That(ForkDetector.ShouldSkip(forkDir, solutionPath, alwaysSkip: true)).IsTrue();
    }

    [Test]
    public async Task SubmoduleOfNotFork_ShouldNotSkip()
    {
        using var temp = new TempDirectory();
        var repoDir = Path.Combine(temp, "repo");
        CreateGitConfig(repoDir, notForkConfig);
        var submoduleDir = CreateSubmodule(repoDir, notForkConfig);

        var solutionPath = Path.Combine(submoduleDir, "test.sln");

        await Assert.That(ForkDetector.ShouldSkip(temp, solutionPath, alwaysSkip: true)).IsFalse();
    }

    [Test]
    public async Task SubmoduleThatIsFork_DiscoveredViaScanning_ShouldSkip()
    {
        using var temp = new TempDirectory();
        var repoDir = Path.Combine(temp, "repo");
        CreateGitConfig(repoDir, notForkConfig);
        var submoduleDir = CreateSubmodule(repoDir, forkConfig);

        var solutionPath = Path.Combine(submoduleDir, "test.sln");

        await Assert.That(ForkDetector.ShouldSkip(temp, solutionPath)).IsTrue();
    }

    const string forkConfig =
        """
        [remote "origin"]
            url = https://github.com/myuser/repo.git
        [remote "upstream"]
            url = https://github.com/original/repo.git
        """;

    const string notForkConfig =
        """
        [remote "origin"]
            url = https://github.com/user/repo.git
        """;

    static void CreateGitConfig(string repoDir, string configContent)
    {
        var gitDir = Path.Combine(repoDir, ".git");
        Directory.CreateDirectory(gitDir);
        File.WriteAllText(Path.Combine(gitDir, "config"), configContent);
    }

    // A submodule at src/lib, as git checks one out: its .git a file naming its git directory,
    // which holds its config, under the .git/modules of the repository holding it
    static string CreateSubmodule(string repoDir, string configContent)
    {
        var submoduleDir = Path.Combine(repoDir, "src", "lib");
        Directory.CreateDirectory(submoduleDir);
        var gitDir = Path.Combine(repoDir, ".git", "modules", "src", "lib");
        Directory.CreateDirectory(gitDir);
        File.WriteAllText(Path.Combine(gitDir, "config"), configContent);
        File.WriteAllText(Path.Combine(submoduleDir, ".git"), "gitdir: ../../.git/modules/src/lib\n");
        return submoduleDir;
    }
}