using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SysMon.Hooks;
using SysMon.Metrics;
using SysMon.Monitor;
using SysMon.Tests.Protocol;
using SysMon.Tests.Transports;

namespace SysMon.Tests.Hooks;

public class HookInputTests
{
    private static HookInput Claude(string json) => HookInput.Parse(HookClientKind.Claude, Encoding.UTF8.GetBytes(json));

    private static HookInput Copilot(string json) => HookInput.Parse(HookClientKind.Copilot, Encoding.UTF8.GetBytes(json));

    [Fact]
    public void Claude_bash_payload()
    {
        var i = Claude("""{"session_id":"s","hook_event_name":"PreToolUse","tool_name":"Bash","tool_input":{"command":"docker run x","description":"d"},"extra":[1,2]}""");
        Assert.Equal(new HookInput("PreToolUse", "Bash", "docker run x", "s"), i);
    }

    [Fact]
    public void Claude_non_shell_tool_has_no_command()
    {
        var i = Claude("""{"hook_event_name":"PostToolUseFailure","tool_name":"Read","tool_input":{"file_path":"/x"}}""");
        Assert.Equal(new HookInput("PostToolUseFailure", "Read", null), i);
    }

    [Fact]
    public void Copilot_tool_args_as_an_object()
    {
        var i = Copilot("""{"sessionId":"s","timestamp":1,"cwd":"/w","toolName":"bash","toolArgs":{"command":"make -j8","description":"x"}}""");
        Assert.Equal("bash", i.ToolName);
        Assert.Equal("s", i.SessionId);
        Assert.Equal("make -j8", i.Command);
    }

    [Fact]
    public void Copilot_tool_args_as_a_string_holding_json()
    {
        var i = Copilot("""{"toolName":"shell","toolArgs":"{\"command\":\"cargo build\"}"}""");
        Assert.Equal("shell", i.ToolName);
        Assert.Equal("cargo build", i.Command);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("null")]
    [InlineData("{\"toolName\":5,\"toolArgs\":\"{broken\"}")]
    [InlineData("{\"tool_input\":[1]}")]
    public void Garbage_never_throws(string json)
    {
        _ = Claude(json);
        var c = Copilot(json);
        Assert.Null(c.Command);
    }
}

public class HookHeavyTests
{
    [Theory]
    [InlineData("docker run x", true)]
    [InlineData("cd /w && make -j8", true)]
    [InlineData("go test ./...", true)]
    [InlineData("dotnet publish -c Release", true)]
    [InlineData("npm ci", true)]
    [InlineData("pytest -x", true)]
    [InlineData("ls -la", false)]
    [InlineData("git status", false)]
    [InlineData("echo makefile", false)]
    [InlineData("cat dockerfile.txt", false)]
    [InlineData("go vet", false)]
    [InlineData("", false)]
    public void Default_regex(string command, bool heavy) =>
        Assert.Equal(heavy, HookDecider.IsHeavy(HookSettings.CompileHeavy(null), command));

    [Theory]
    [InlineData("echo docker is great", false)]
    [InlineData("git commit -m \"make it work\"", false)]
    [InlineData("git commit -m 'a; docker build .'", false)]
    [InlineData("echo \"x && docker ps\"", false)]
    [InlineData("grep -r \"npm install\" .", false)]
    [InlineData("echo hi # docker run x", false)]
    [InlineData("cd x && docker build .", true)]
    [InlineData("cd x; make", true)]
    [InlineData("false || cargo build", true)]
    [InlineData("sudo -E docker run x", true)]
    [InlineData("sudo -u root -H make", true)]
    [InlineData("FOO=1 make -j8", true)]
    [InlineData("FOO=1 BAR=\"a b\" make -j8", true)]
    [InlineData("env A=1 -i dotnet build", true)]
    [InlineData("time dotnet test", true)]
    [InlineData("nice -n 10 cargo build", true)]
    [InlineData("ionice -c 3 nice make", true)]
    [InlineData("timeout 30m go test ./...", true)]
    [InlineData("nohup npm ci &", true)]
    [InlineData("exec docker run x", true)]
    [InlineData("command docker run x", true)]
    [InlineData("ls | xargs docker start", true)]
    [InlineData("ls | xargs -n 1 -P 4 make", true)]
    [InlineData("echo $(docker run x)", true)]
    [InlineData("echo \"$(docker run x)\"", true)]
    [InlineData("echo `make`", true)]
    [InlineData("echo `make -n`", false)] // a dry run
    [InlineData("(cd x && make)", true)]
    [InlineData("echo hi\ndocker build .\necho done", true)]
    [InlineData("echo hi\r\nls\r\ngit status", false)]
    [InlineData("#!/bin/bash\nset -e\n# docker is nice\necho start\nif true; then\n  make -j4\nfi", true)]
    [InlineData("#!/bin/bash\nset -e\n# docker is nice\necho start\nif true; then\n  echo make\nfi", false)]
    [InlineData("bash -c 'cd x && make'", true)]
    [InlineData("bash -c 'echo make'", false)]
    [InlineData("/usr/bin/docker run x", true)]
    [InlineData("~/.cargo/bin/cargo build", true)]
    [InlineData("./node_modules/.bin/yarn install", true)]
    [InlineData("\"/usr/bin/docker\" run x", true)]
    [InlineData("/usr/bin/sudo docker run x", true)]
    [InlineData("/opt/dockerish/tool run", false)]
    [InlineData("cat /usr/bin/docker", false)]
    [InlineData("ls ./make", false)]
    [InlineData("echo \"unterminated docker", false)]
    [InlineData("echo ((( make", true)] // a subshell opens: make is a command
    [InlineData("sudo", false)]
    [InlineData("sudo -u", false)]
    [InlineData("a=b", false)]
    public void Default_regex_matches_only_in_command_position(string command, bool heavy) =>
        Assert.Equal(heavy, HookDecider.IsHeavy(HookSettings.CompileHeavy(null), command));

    [Theory]
    // looking and freeing memory must stay possible at critical
    [InlineData("docker ps", false)]
    [InlineData("docker stop abc", false)]
    [InlineData("docker kill $(docker ps -q)", false)]
    [InlineData("docker ps -q | xargs docker rm -f", false)]
    [InlineData("docker logs run", false)]
    [InlineData("docker compose -f a.yml down", false)]
    [InlineData("docker-compose down", false)]
    [InlineData("docker system prune", false)]
    [InlineData("docker --version", false)]
    [InlineData("podman stats --no-stream", false)]
    // starting work is refused, whatever options come first
    [InlineData("docker --context lab -D run x", true)]
    [InlineData("docker container run x", true)]
    [InlineData("docker buildx build .", true)]
    [InlineData("docker start abc", true)]
    [InlineData("docker compose -f a.yml --profile dev up -d", true)]
    [InlineData("docker-compose up", true)]
    [InlineData("podman pull x", true)]
    [InlineData("docker compose scale web=3", true)]
    [InlineData("docker service create x", true)]
    [InlineData("docker service ls", false)]
    [InlineData("docker stack deploy -c a.yml s", true)]
    [InlineData("docker stack rm s", false)]
    [InlineData("podman kube play a.yml", true)]
    [InlineData("podman pod start p", true)]
    // line continuations, substitutions and quoted option values do not hide the subcommand
    [InlineData("docker compose -f a.yml \\\n  up -d", true)]
    [InlineData("docker \\\r\n run x", true)]
    [InlineData("docker compose -f a.yml \\\n  down", false)]
    [InlineData("echo a \\\n make", false)]
    [InlineData("docker compose -f \"$(pwd)/a.yml\" up -d", true)]
    [InlineData("docker compose -f $(pwd)/a.yml up -d", true)]
    [InlineData("docker compose -f `pwd`/a.yml up -d", true)]
    [InlineData("docker compose -f \"$(pwd)/a.yml\" down", false)]
    [InlineData("docker compose -f <(cat a.yml) up", true)]
    [InlineData("docker compose --env-file \"my file.env\" up -d", true)]
    [InlineData("docker compose --env-file 'my file.env' -f my\\ a.yml up", true)]
    [InlineData("docker compose --env-file \"my up file\" down", false)]
    [InlineData("docker stop \"$(docker ps -q | head -1)\" && make", true)]
    [InlineData("FOO=$(date) make", true)]
    [InlineData("echo $(date) make", false)]
    [InlineData("docker compose -f \"$(pwd", false)]
    [InlineData("make $(nproc", true)]
    [InlineData("buildah bud .", true)]
    // lookups and names that only begin alike
    [InlineData("command -v docker", false)]
    [InlineData("command -v make && echo yes", false)]
    [InlineData("make --version", false)]
    [InlineData("cargo -V", false)]
    [InlineData("make-foo", false)]
    [InlineData("make>log", true)]
    [InlineData("make -v all", true)]
    // launchers and wrappers scripts
    [InlineData("uv run pytest -n 8", true)]
    [InlineData("uv run --with x python -m pytest", true)]
    [InlineData("python3.12 -m pytest", true)]
    [InlineData("python script.py", false)]
    [InlineData("uv run script.py", false)]
    [InlineData("npx --yes jest", true)]
    [InlineData("npx prettier .", false)]
    [InlineData("./gradlew build", true)]
    [InlineData("./mvnw package", true)]
    [InlineData("bun test", true)]
    [InlineData("ls | xargs -i docker run {}", true)]
    public void Default_pattern_refuses_starting_work_but_not_looking_or_stopping(string command, bool heavy) =>
        Assert.Equal(heavy, HookDecider.IsHeavy(HookSettings.CompileHeavy(null), command));

    [Theory]
    [InlineData("npm i", true)]
    [InlineData("npm t", true)]
    [InlineData("npm start", true)]
    [InlineData("npm --prefix web ci", true)]
    [InlineData("npm -w api run build", true)]
    [InlineData("npm --silent run build", true)]
    [InlineData("npm exec -- jest", true)]
    [InlineData("bun i", true)]
    [InlineData("dotnet run", true)]
    [InlineData("dotnet restore", true)]
    [InlineData("dotnet pack -c Release", true)]
    [InlineData("go run ./cmd/x", true)]
    [InlineData("go install ./...", true)]
    [InlineData("go -C svc test ./...", true)]
    [InlineData("cmake --build build -j", true)]
    [InlineData("ctest -j8", true)]
    [InlineData("npx playwright test", true)]
    [InlineData("python -m unittest", true)]
    [InlineData("python -X dev -m pytest", true)]
    [InlineData("uvx pytest", true)]
    [InlineData("stdbuf -oL make -j8", true)]
    [InlineData("stdbuf -o L -e 0 make", true)]
    [InlineData("setsid docker run x", true)]
    [InlineData("setsid -f make", true)]
    [InlineData("make", true)]
    [InlineData("make clean all", true)]
    [InlineData("make -C clean", true)]
    [InlineData("make -C clean all", true)]
    [InlineData("make -f clean", true)]
    [InlineData("make cleanup", true)]
    [InlineData("make clean install -j8", true)]
    [InlineData("make test ARGS=\"-n 4\"", true)]
    [InlineData("make clean > log all", true)]
    [InlineData("make -C x -j4", true)]
    [InlineData("make help2", true)]
    [InlineData("cargo clean-all", true)]
    [InlineData("cargo run -- clean", true)]
    [InlineData("cargo test help", true)]
    [InlineData("cargo +nightly build", true)]
    [InlineData("cargo --config clean build", true)]
    [InlineData("cargo build --features clean", true)]
    [InlineData("pnpm", true)]
    [InlineData("pnpm install", true)]
    [InlineData("pnpm --filter list build", true)]
    [InlineData("pnpm -F why run build", true)]
    [InlineData("pnpm store add x", true)]
    [InlineData("pnpm run clean", true)]
    [InlineData("pnpm exec jest --help", true)]
    [InlineData("yarn", true)]
    [InlineData("yarn install", true)]
    [InlineData("yarn workspace why build", true)]
    [InlineData("yarn --cwd list build", true)]
    [InlineData("yarn run list", true)]
    [InlineData("ninja", true)]
    [InlineData("ninja -v", true)]
    [InlineData("ninja -C out clean all", true)]
    [InlineData("mvn clean install", true)]
    [InlineData("./gradlew clean build", true)]
    [InlineData("cmake --build build --target clean install", true)]
    [InlineData("cmake --build build --target cleanup", true)]
    [InlineData("go test -v", true)]
    [InlineData("pytest -v", true)]
    [InlineData("tox -v", true)]
    [InlineData("docker run x --help", true)]
    [InlineData("docker run --name --help x", true)]
    [InlineData("npm run build --help", true)]
    // cleaning, listing, explaining and dry runs
    [InlineData("cargo clean", false)]
    [InlineData("make clean", false)]
    [InlineData("pnpm store prune", false)]
    [InlineData("yarn cache clean", false)]
    [InlineData("make help", false)]
    [InlineData("make -n", false)]
    [InlineData("cargo --list", false)]
    [InlineData("cargo fmt", false)]
    [InlineData("pnpm ls", false)]
    [InlineData("yarn why react", false)]
    [InlineData("docker run --help", false)]
    [InlineData("make -j8 clean", false)]
    [InlineData("make -j 8 clean", false)]
    [InlineData("make -j $(nproc) clean", false)]
    [InlineData("make -C sub clean V=1", false)]
    [InlineData("make clean distclean", false)]
    [InlineData("make clean 2>&1", false)]
    [InlineData("make clean >/dev/null 2>&1; ls", false)]
    [InlineData("make -n all", false)]
    [InlineData("make all --dry-run -j4", false)]
    [InlineData("make -n all 2>&1 | head", false)]
    [InlineData("make -h", false)]
    [InlineData("cargo +nightly clean", false)]
    [InlineData("cargo --color never tree", false)]
    [InlineData("cargo clean -p x --release", false)]
    [InlineData("cargo build --help", false)]
    [InlineData("cargo help build", false)]
    [InlineData("cargo --explain E0308", false)]
    [InlineData("pnpm --filter web why react", false)]
    [InlineData("pnpm -C web list", false)]
    [InlineData("pnpm run --help", false)]
    [InlineData("yarn workspace web why react", false)]
    [InlineData("yarn --cwd web cache clean", false)]
    [InlineData("yarn -v", false)]
    [InlineData("ninja -C out clean", false)]
    [InlineData("ninja -t clean", false)]
    [InlineData("ninja -n", false)]
    [InlineData("./gradlew --stop", false)]
    [InlineData("./gradlew clean", false)]
    [InlineData("mvn clean", false)]
    [InlineData("cmake --build build --target clean", false)]
    [InlineData("cmake -S . -B build", false)]
    [InlineData("cmake --version", false)]
    [InlineData("ctest -N", false)]
    [InlineData("npm ls", false)]
    [InlineData("npm cache clean --force", false)]
    [InlineData("npm --prefix web ls", false)]
    [InlineData("npm -v", false)]
    [InlineData("bun --version", false)]
    [InlineData("go version", false)]
    [InlineData("go mod tidy", false)]
    [InlineData("dotnet clean", false)]
    [InlineData("dotnet --info", false)]
    [InlineData("dotnet run --help", false)]
    [InlineData("python -m venv x", false)]
    [InlineData("npx playwright --version", false)]
    [InlineData("docker compose up --help", false)]
    [InlineData("docker compose -f a.yml up --help 2>&1", false)]
    [InlineData("stdbuf -oL docker ps", false)]
    [InlineData("setsid -f tail -f x", false)]
    public void Heavy_subcommands_are_refused_in_every_form_and_harmless_ones_pass(string command, bool heavy) =>
        Assert.Equal(heavy, HookDecider.IsHeavy(HookSettings.CompileHeavy(null), command));

    [Theory]
    // the flag has another meaning here, or the script or program that is started gets it
    [InlineData("docker compose up -V", true)] // renews the anonymous volumes
    [InlineData("docker-compose -f a.yml up -V", true)]
    [InlineData("ctest -V", true)] // verbose
    [InlineData("./gradlew -V", true)] // prints the version and goes on
    [InlineData("mvn -V", true)]
    [InlineData("npm test -V", true)]
    [InlineData("npm ci -V", true)]
    [InlineData("dotnet run -V", true)]
    [InlineData("dotnet run --version", true)]
    [InlineData("dotnet test --help", true)] // builds first with Microsoft.Testing.Platform
    [InlineData("dotnet test -h", true)]
    [InlineData("bun test --version", true)]
    [InlineData("bun start --help", true)]
    [InlineData("pnpm test --help", true)]
    [InlineData("pnpm --filter web build -h", true)]
    [InlineData("pnpm exec --help", true)] // looks for a program named --help
    [InlineData("yarn test --help", true)]
    [InlineData("yarn build --version", true)]
    [InlineData("yarn workspace web test -h", true)]
    // here the tool itself answers
    [InlineData("pytest -V", false)]
    [InlineData("uv run python -m pytest -V", false)]
    [InlineData("pytest --version", false)]
    [InlineData("ctest --version", false)]
    [InlineData("./gradlew --version", false)]
    [InlineData("npm test --help", false)]
    [InlineData("bun test -h", false)]
    [InlineData("yarn install --help", false)]
    [InlineData("yarn workspace web add --help", false)]
    [InlineData("pnpm add -h 2>&1", false)]
    [InlineData("dotnet run --help", false)]
    [InlineData("dotnet build -h", false)]
    public void A_help_or_version_flag_passes_only_where_the_tool_answers_it(string command, bool heavy) =>
        Assert.Equal(heavy, HookDecider.IsHeavy(HookSettings.CompileHeavy(null), command));

    [Theory]
    [InlineData("git commit -m \"$(cat <<'EOF'\nFix\n\nmake it's parser stricter\nEOF\n)\"", false)]
    [InlineData("git commit -m \"$(cat <<'EOF'\nmake\nEOF\n)\" && make", true)]
    [InlineData("cat > README.md <<EOF\ndocker run x\nEOF", false)]
    [InlineData("cat > README.md <<EOF\ndocker run x\nEOF\ndocker run x", true)]
    [InlineData("cat <<'EOF'\nmake", false)]                             // no end: the rest is the body
    [InlineData("cat <<-EOF\n\tmake\n\tEOF\nls", false)]
    [InlineData("cat <<EOF\r\nmake\r\nEOF\r\nls", false)]
    [InlineData("cat <<A <<'B'\nmake\nA\nmake\nB\nls", false)]
    [InlineData("cat <<A <<'B'\nmake\nA\nmake\nB\nmake", true)]
    [InlineData("cat <<EOF | docker run -i x\nhello\nEOF", true)]        // the rest of the line still counts
    [InlineData("cat <<EOF\n\"$(docker run x)\"\nEOF", true)]          // expanded in an unquoted body
    [InlineData("cat <<EOF\na `make` b\nEOF", true)]
    [InlineData("cat <<'EOF'\n$(docker run x)\nEOF", false)]            // but not in a quoted one
    [InlineData("bash <<'EOF'\ncd x\nmake\nEOF", true)]                 // a shell runs its body
    [InlineData("sudo bash -s <<EOF\necho make\nEOF", false)]
    [InlineData("cat <<'EOF' | bash\nmake\nEOF", true)]                   // also at the end of a pipe
    [InlineData("cat <<'EOF' | sudo bash -eo pipefail -s x\nmake\nEOF", true)]
    [InlineData("bash > log <<'EOF'\nmake\nEOF", true)]
    [InlineData("bash x.sh <<'EOF'\nmake\nEOF", false)]                   // here it is only the script's input
    [InlineData("cat <<'EOF' | grep bash\nmake\nEOF", false)]
    [InlineData("let x=1<<2\nmake", true)]
    [InlineData("cat <<< make\nls", false)]
    [InlineData("cat <<< x\nmake", true)]
    [InlineData("n=$((1<<k))\nmake", true)]                               // a shift, not a here-document
    [InlineData("echo \"$((1<<k))\"\nmake", true)]
    [InlineData("echo \"$(date) make it\"", false)]                      // still the same quoted word
    [InlineData("echo \"$(date)make it\"", false)]
    [InlineData("echo \"`date` make it\"; make", true)]
    public void Here_document_bodies_are_not_commands(string command, bool heavy) =>
        Assert.Equal(heavy, HookDecider.IsHeavy(HookSettings.CompileHeavy(null), command));

    [Fact]
    public void A_custom_pattern_is_applied_to_each_normalized_command_unanchored()
    {
        var zip = HookSettings.CompileHeavy("zip");
        Assert.True(HookDecider.IsHeavy(zip, "cd x && sudo -E zip -r a b"));
        Assert.True(HookDecider.IsHeavy(zip, "echo zip"));           // unanchored: any place within a command
        Assert.False(HookDecider.IsHeavy(zip, "docker run x"));
        var docker = HookSettings.CompileHeavy("^docker\\b");
        Assert.True(HookDecider.IsHeavy(docker, "FOO=1 sudo docker run x"));   // ^ is the start of the normalized command
        Assert.False(HookDecider.IsHeavy(docker, "echo docker"));
    }

    [Fact]
    public void Segments_are_cut_outside_quotes_and_wrappers_removed()
    {
        Assert.Equal(["echo a", "docker ps", "x y"], ShellCommandSegments.Commands("echo a; sudo -E docker ps | FOO=1 x y"));
        Assert.Equal(["echo 'a;b' \"c|d\""], ShellCommandSegments.Commands("echo 'a;b' \"c|d\""));
        Assert.Equal(["docker ps", "echo \"$\""], ShellCommandSegments.Commands("echo \"$(docker ps)\""));
    }

    [Fact]
    public void Long_and_hostile_input_stays_fast_and_never_throws()
    {
        var heavy = HookSettings.CompileHeavy(null);
        var inputs = new[]
        {
            new string('(', 100_000), new string('"', 100_000), new string('`', 50_000), string.Concat(Enumerable.Repeat("$(", 50_000)),
            string.Concat(Enumerable.Repeat("a=b ", 50_000)), string.Concat(Enumerable.Repeat("sudo ", 50_000)) + "docker",
            string.Concat(Enumerable.Repeat("echo \"$(", 20_000)), new string(';', 100_000), string.Concat(Enumerable.Repeat("bash -c '", 5000)),
            new string('\\', 100_001), string.Concat(Enumerable.Repeat("docker\n", 20_000)),
            string.Concat(Enumerable.Repeat("cat <<a\n", 20_000)), string.Concat(Enumerable.Repeat("bash <<a <<b\n$(", 5000)),
            "docker" + string.Concat(Enumerable.Repeat(" -a b", 20_000)), "docker" + string.Concat(Enumerable.Repeat(" -a \"b c\"", 20_000)), "docker -" + new string('a', 20_000) + "\"",
            string.Concat(Enumerable.Repeat("$(", 20_000)), string.Concat(Enumerable.Repeat("$(a <<b | bash\n", 5000)), "uv run" + string.Concat(Enumerable.Repeat(" -a", 20_000)),
            "make" + string.Concat(Enumerable.Repeat(" clean", 20_000)) + " all", "make" + string.Concat(Enumerable.Repeat(" -j 1 a=b clean", 20_000)) + " x",
            "make clean " + new string('>', 20_000) + " a b", "make clean" + string.Concat(Enumerable.Repeat(" 2>a", 20_000)) + " b", "make" + new string(' ', 20_000) + "x",
            "cargo" + string.Concat(Enumerable.Repeat(" -Z a", 20_000)) + " build", "npm" + string.Concat(Enumerable.Repeat(" -w a", 20_000)) + " x", "cmake --build" + string.Concat(Enumerable.Repeat(" -t clean", 20_000)) + " x",
        };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        foreach (var input in inputs) _ = HookDecider.IsHeavy(heavy, input);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
    }

    [Theory]
    [InlineData(HookClientKind.Claude, "{\"hook_event_name\":\"PreToolUse\",\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"echo docker is great\"}}", false)]
    [InlineData(HookClientKind.Claude, "{\"hook_event_name\":\"PreToolUse\",\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"cd /w && docker build .\"}}", true)]
    [InlineData(HookClientKind.Copilot, "{\"toolName\":\"bash\",\"toolArgs\":\"{\\\"command\\\":\\\"echo docker is great\\\"}\"}", false)]
    [InlineData(HookClientKind.Copilot, "{\"toolName\":\"bash\",\"toolArgs\":{\"command\":\"sudo docker run x\"}}", true)]
    public void Client_inputs_reach_the_command_check(HookClientKind client, string json, bool heavy)
    {
        var input = HookInput.Parse(client, System.Text.Encoding.UTF8.GetBytes(json));
        Assert.Equal(heavy, HookDecider.IsHeavy(HookSettings.CompileHeavy(null), input.Command));
    }

    [Fact]
    public void Custom_regex_is_used_and_invalid_falls_back_to_the_default()
    {
        Assert.True(HookDecider.IsHeavy(HookSettings.CompileHeavy("^zip\\b"), "zip -r a"));
        Assert.False(HookDecider.IsHeavy(HookSettings.CompileHeavy("^zip\\b"), "docker run x"));
        Assert.True(HookDecider.IsHeavy(HookSettings.CompileHeavy("([unclosed"), "docker run x"));
        // A catastrophic custom pattern hits the match timeout: "not heavy", no exception.
        Assert.False(HookDecider.IsHeavy(HookSettings.CompileHeavy("^(a+)+$"), new string('a', 60) + "!"));
    }

    [Fact]
    public void A_command_gets_a_second_because_a_hook_short_of_memory_is_slow()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), HookSettings.CompileHeavy(null).MatchTimeout);
        Assert.Equal(TimeSpan.FromSeconds(1), HookSettings.CompileHeavy("zip").MatchTimeout);
    }

    [Fact]
    public void The_default_pattern_is_built_once()
    {
        var pattern = HookSettings.CompileHeavy(null);
        foreach (var text in new[] { null, " ", "([unclosed", HookSettings.DefaultHeavy }) Assert.Same(pattern, HookSettings.CompileHeavy(text));
        Assert.True(HookSettings.IsDefault(pattern));
        Assert.False(HookSettings.IsDefault(HookSettings.CompileHeavy("zip")));
    }

    [Theory]
    [InlineData(HookClientKind.Claude, "Bash", true)]
    [InlineData(HookClientKind.Claude, "bash", false)]
    [InlineData(HookClientKind.Claude, "Read", false)]
    [InlineData(HookClientKind.Copilot, "bash", true)]
    [InlineData(HookClientKind.Copilot, "Shell", true)]
    [InlineData(HookClientKind.Copilot, "edit", false)]
    [InlineData(HookClientKind.Copilot, null, false)]
    public void Shell_tools(HookClientKind client, string? tool, bool shell) =>
        Assert.Equal(shell, HookDecider.IsShellTool(client, tool));

    [Fact]
    public void Settings_defaults_and_overrides()
    {
        var d = HookSettings.Load(_ => null);
        Assert.Equal(1000, d.TimeoutMs);
        Assert.Equal(1000, HookSettings.DefaultTimeoutMs);
        Assert.Equal(2000, d.EarlyOomTimeoutMs);
        Assert.Equal(HookSettings.NoRepeat, d.Repeat);
        Assert.Equal(HookSettings.NoRepeat, HookSettings.Load(n => n == "SYSMON_HOOK_REPEAT_S" ? "x" : null).Repeat);
        Assert.Equal(TimeSpan.Zero, HookSettings.Load(n => n == "SYSMON_HOOK_REPEAT_S" ? "0" : null).Repeat);
        var s = HookSettings.Load(n => n switch { "SYSMON_HOOK_TIMEOUT_MS" => "500", "SYSMON_HOOK_REPEAT_S" => "5", _ => null });
        Assert.Equal(500, s.TimeoutMs);
        Assert.Equal(TimeSpan.FromSeconds(5), s.Repeat);
        Assert.Equal(1000, HookSettings.Load(n => n == "SYSMON_HOOK_TIMEOUT_MS" ? "abc" : null).TimeoutMs);
        Assert.Equal(7000, HookSettings.Load(n => n == "SYSMON_HOOK_EARLYOOM_TIMEOUT_MS" ? "7000" : null).EarlyOomTimeoutMs);
        Assert.Equal(2000, HookSettings.Load(n => n == "SYSMON_HOOK_EARLYOOM_TIMEOUT_MS" ? "0" : null).EarlyOomTimeoutMs);
    }
}

public class HookClientKillParsingTests
{
    private const string Unidentified = """{"at":"2026-12-12T21:08:48+00:00","signal":"SIGTERM","pid":11022,"name":"codex","rss_mib":8,"uid":1002,"user":"clu","ppid":null,"parent":null,"cgroup":null,"unit":null,"container_id":null,"identified_by":null}""";
    private const string Identified = """{"at":"2026-12-12T21:09:00+00:00","signal":"SIGTERM","pid":4978,"name":"bash","rss_mib":1661,"uid":0,"user":"root","ppid":900,"parent":"containerd-shim","cgroup":null,"unit":null,"container_id":"eff86e7b774b","identified_by":"live"}""";

    private static List<EarlyOomKill> Parse(string kills)
    {
        using var doc = JsonDocument.Parse("{\"kills\":[" + kills + "]}");
        return HookClient.ParseKills(doc.RootElement);
    }

    [Fact]
    public void An_unidentified_kill_with_null_fields_parses_and_is_explained_without_the_missing_parts()
    {
        var k = Assert.Single(Parse(Unidentified));
        Assert.Equal(11022, k.Pid);
        Assert.Equal(8, k.RssMib);
        Assert.Equal(1002, k.Uid);
        Assert.Null(k.Identity!.Ppid);
        Assert.Null(k.Identity.Parent);
        Assert.Equal("pid 11022, 8 MiB, uid 1002 clu", HookDecider.Identity(k));
    }

    [Fact]
    public void Unidentified_and_identified_kills_are_both_explained()
    {
        var kills = Parse(Unidentified + "," + Identified);
        Assert.Equal(2, kills.Count);
        var now = new DateTimeOffset(2026, 12, 12, 21, 9, 30, TimeSpan.Zero);
        var text = HookDecider.Decide(HookClientKind.Claude, HookEvent.PostToolUse, new HookInput("PostToolUse", "Bash", "ls"),
            null, kills, HookState.Empty, now, HookSettings.Load(_ => null)).Output!.Text;
        Assert.Contains("earlyoom killed \"codex\" (pid 11022, 8 MiB, uid 1002 clu)", text);
        Assert.Contains("earlyoom killed \"bash\" (pid 4978, 1661 MiB, uid 0 root, parent \"containerd-shim\", container eff86e7b774b)", text);
    }

    [Theory]
    [InlineData("""{"name":"x","pid":null,"rss_mib":5}""", 0, 5L)]
    [InlineData("""{"name":"x","pid":"12","rss_mib":null}""", 0, null)]
    [InlineData("""{"name":"x","pid":99999999999,"rss_mib":"8"}""", 0, null)]
    [InlineData("""{"name":"x","rss_mib":true,"uid":[1],"ppid":{}}""", 0, null)]
    public void Null_missing_string_or_out_of_range_numbers_do_not_throw(string kill, int pid, long? rss)
    {
        var k = Assert.Single(Parse(kill));
        Assert.Equal(pid, k.Pid);
        Assert.Equal(rss, k.RssMib);
        Assert.Null(k.Uid);
    }

    [Fact]
    public void Non_object_entries_are_skipped_and_the_rest_is_kept()
    {
        var kills = Parse("null,3," + Identified);
        Assert.Equal(4978, Assert.Single(kills).Pid);
    }
}

public class HookDeciderTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly HookSettings S = HookSettings.Load(_ => null);
    private static readonly HookHealth Ok = new("ok", []);
    private static readonly HookHealth Warn = new("warn", ["RAM 18% available (warn below 20%).", "Reduce parallelism."]);
    private static readonly HookHealth Crit = new("critical", ["RAM 4% available (critical below 5%).", "Stop starting new work"]);
    private static readonly HookInput Docker = new("PreToolUse", "Bash", "docker run x");
    private static readonly HookInput Ls = new("PreToolUse", "Bash", "ls");

    private static HookDecision D(HookClientKind c, HookEvent e, HookInput i, HookHealth? h, HookState? st = null,
        DateTimeOffset? now = null, IReadOnlyList<EarlyOomKill>? kills = null) =>
        HookDecider.Decide(c, e, i, h, kills, st ?? HookState.Empty, now ?? T0, S);

    [Fact]
    public void The_pattern_is_built_only_when_a_command_has_to_be_judged()
    {
        var settings = HookSettings.Load(_ => null);
        void Run(HookEvent evt, HookInput input, HookHealth health) =>
            HookDecider.Decide(HookClientKind.Claude, evt, input, health, null, HookState.Empty, T0, settings);
        Run(HookEvent.PreToolUse, Docker, Ok);
        Run(HookEvent.PreToolUse, Docker, Warn);
        Run(HookEvent.PostToolUse, Docker, Crit);
        Run(HookEvent.PreToolUse, Docker with { ToolName = "Read" }, Crit);
        Assert.False(settings.Heavy.IsValueCreated);

        Run(HookEvent.PreToolUse, Docker, Crit);
        Assert.True(settings.Heavy.IsValueCreated);
    }

    [Fact]
    public void Ok_is_silent()
    {
        Assert.Null(D(HookClientKind.Claude, HookEvent.PreToolUse, Ls, Ok).Output);
        Assert.Null(D(HookClientKind.Copilot, HookEvent.PostToolUse, Ls, Ok).Output);
    }

    [Fact]
    public void Claude_warn_is_context_before_the_tool_only()
    {
        var pre = D(HookClientKind.Claude, HookEvent.PreToolUse, Ls, Warn);
        Assert.False(pre.Output!.Deny);
        Assert.Contains("warn", pre.Output.Text);
        Assert.Contains("RAM 18%", pre.Output.Text);
        Assert.Equal("sysmon: host health is warn: RAM 18% available (warn below 20%); Reduce parallelism.", pre.Output.Text);
        Assert.Null(D(HookClientKind.Claude, HookEvent.PostToolUse, Ls, null).Output);
        // Claude's post hook sees health only for the earlyoom gating: no warn context, or it would be doubled.
        var post = D(HookClientKind.Claude, HookEvent.PostToolUse, Ls, Warn);
        Assert.Null(post.Output);
        Assert.Equal(T0, post.State.LastNonOkAt);
        Assert.Null(post.State.LastInjectedAt);
    }

    [Fact]
    public void Claude_post_at_warn_gives_only_the_kill_explainer()
    {
        var kill = new EarlyOomKill("2026-12-10T11:59:30+0000", "SIGKILL", 5, "cc1plus", 900);
        var o = D(HookClientKind.Claude, HookEvent.PostToolUse, Ls, Warn, kills: [kill]).Output!;
        Assert.DoesNotContain("host health", o.Text);
        Assert.StartsWith("earlyoom killed \"cc1plus\"", o.Text);
    }

    [Fact]
    public void A_non_ok_status_is_recorded_by_every_hook_and_ok_does_not_clear_it()
    {
        foreach (var client in new[] { HookClientKind.Claude, HookClientKind.Copilot })
            foreach (var evt in new[] { HookEvent.PreToolUse, HookEvent.PostToolUse })
            {
                Assert.Equal(T0, D(client, evt, Ls, Warn).State.LastNonOkAt);
                Assert.Equal(T0, D(client, evt, Ls, Crit).State.LastNonOkAt);
            }

        // A denial records it too, but leaves the throttle fields alone.
        Assert.Equal(HookState.Empty with { LastNonOkAt = T0 }, D(HookClientKind.Claude, HookEvent.PreToolUse, Docker, Crit).State);
        var seen = HookState.Empty with { LastNonOkAt = T0 };
        Assert.Equal(T0, D(HookClientKind.Claude, HookEvent.PostToolUse, Ls, Ok, seen, T0.AddSeconds(10)).State.LastNonOkAt);
    }

    [Theory]
    [InlineData("ok", null, false)]
    [InlineData("ok", 60, true)]
    [InlineData("ok", 120, true)]
    [InlineData("ok", 200, false)]
    [InlineData("warn", null, true)]
    [InlineData("critical", 500, true)]
    public void Earlyoom_gate_on_a_post_hook(string status, int? seenSecondsAgo, bool expected)
    {
        var state = seenSecondsAgo is { } s ? HookState.Empty with { LastNonOkAt = T0.AddSeconds(-s) } : HookState.Empty;
        Assert.Equal(expected, HookDecider.NeedsEarlyOom(HookEvent.PostToolUse, new HookHealth(status, []), state, T0));
        Assert.False(HookDecider.NeedsEarlyOom(HookEvent.PreToolUse, new HookHealth(status, []), state, T0));
    }

    private static HookHealth WithKill(string status, int secondsAgo) =>
        new(status, [], T0.AddSeconds(-secondsAgo).ToString("yyyy-MM-dd'T'HH:mm:ss'+0000'", System.Globalization.CultureInfo.InvariantCulture));

    [Theory]
    [InlineData("ok", 30, false, true)]       // a new kill: ask even with ok health and no recent non-ok
    [InlineData("warn", 30, false, true)]
    [InlineData("ok", 300, false, false)]     // older than the 120 s window: nothing to report
    [InlineData("critical", 300, false, false)]
    [InlineData("ok", 30, true, false)]       // already reported (state.LastKillAt is newer or equal)
    [InlineData("critical", 30, true, false)] // known last kill wins over the status gate
    public void Earlyoom_is_called_when_last_kill_at_is_newer_than_the_reported_kill(string status, int secondsAgo, bool reported, bool expected)
    {
        var state = reported ? HookState.Empty with { LastKillAt = T0.AddSeconds(-secondsAgo) } : HookState.Empty;
        Assert.Equal(expected, HookDecider.NeedsEarlyOom(HookEvent.PostToolUse, WithKill(status, secondsAgo), state, T0));
        Assert.False(HookDecider.NeedsEarlyOom(HookEvent.PreToolUse, WithKill(status, secondsAgo), state, T0));
    }

    [Fact]
    public void A_kill_newer_than_the_reported_one_is_called_for_and_an_unparsable_last_kill_falls_back_to_the_old_gate()
    {
        var reported = HookState.Empty with { LastKillAt = T0.AddSeconds(-60) };
        Assert.True(HookDecider.NeedsEarlyOom(HookEvent.PostToolUse, WithKill("ok", 10), reported, T0));
        Assert.True(HookDecider.NeedsEarlyOom(HookEvent.PostToolUse, new HookHealth("warn", [], "garbage"), HookState.Empty, T0));
        Assert.False(HookDecider.NeedsEarlyOom(HookEvent.PostToolUse, new HookHealth("ok", [], "garbage"), HookState.Empty, T0));
        Assert.True(HookDecider.NeedsEarlyOom(HookEvent.PostToolUse, new HookHealth("ok", [], null), HookState.Empty with { LastNonOkAt = T0.AddSeconds(-60) }, T0));
    }

    [Fact]
    public void Kill_text_includes_the_identity_and_omits_unknown_parts()
    {
        var full = new EarlyOomKill("2026-12-10T11:59:30+0000", "SIGTERM", 4978, "bash", 1661, 0,
            new KillIdentity(0, "root", 900, "containerd-shim", "/system.slice/docker-x.scope", "docker-x.scope", "eff86e7b774b", "live"));
        var text = D(HookClientKind.Claude, HookEvent.PostToolUse, Ls, null, kills: [full]).Output!.Text;
        Assert.StartsWith("earlyoom killed \"bash\" (pid 4978, 1661 MiB, uid 0 root, parent \"containerd-shim\", container eff86e7b774b) at 2026-12-10T11:59:30+0000 because", text);
        Assert.Contains("this is not a bug in the code. Reduce parallelism and retry.", text);

        var unit = new EarlyOomKill("2026-12-10T11:59:30+0000", "SIGTERM", 5, "node", null, 1000,
            new KillIdentity(1000, null, null, null, null, "claude-rc.service", null, "snapshot"));
        Assert.StartsWith("earlyoom killed \"node\" (pid 5, uid 1000, unit \"claude-rc.service\") at",
            D(HookClientKind.Claude, HookEvent.PostToolUse, Ls, null, kills: [unit]).Output!.Text);

        var bare = new EarlyOomKill("2026-12-10T11:59:30+0000", "SIGTERM", 6, "sh", 12, null, KillIdentity.Unknown);
        Assert.StartsWith("earlyoom killed \"sh\" (pid 6, 12 MiB) at", D(HookClientKind.Claude, HookEvent.PostToolUse, Ls, null, kills: [bare]).Output!.Text);
    }

    [Theory]
    [InlineData("bash", "\"bash\"")]
    [InlineData("Web Content", "\"Web Content\"")]
    [InlineData("a\nb\r\tc", "\"abc\"")]
    [InlineData("a\0b\u001b[31m\u007f\u0085c", "\"ab[31mc\"")]
    [InlineData("a\u2028b\u2029c\u202ed\u200be", "\"abcde\"")]
    [InlineData("x\" (pid 1)", "\"x\\\" (pid 1)\"")]
    [InlineData("x\\\"y", "\"x\\\\\\\"y\"")]
    [InlineData("x\\", "\"x\\\\\"")]
    [InlineData("é🐧", "\"é🐧\"")]
    [InlineData("\n", "\"\"")]
    public void Names_are_quoted_escaped_and_stripped_of_control_characters(string name, string expected) =>
        Assert.Equal(expected, HookDecider.Quoted(name));

    [Theory]
    [InlineData(EarlyOomKill.EarlyOomKiller, null)]
    [InlineData(EarlyOomKill.KernelKiller, "memcg")]
    [InlineData(EarlyOomKill.KernelKiller, "global")]
    public void Untrusted_names_are_sanitized_in_every_kill_text(string killer, string? constraint)
    {
        var kill = new EarlyOomKill("2026-12-10T11:59:30+0000", "SIGKILL", 7, "a\"\nb", 1, 1000,
            new KillIdentity(1000, "u\ns", 9, "p\"\nq", null, "x\"\ny.service", null, "live"), killer, constraint);
        var text = D(HookClientKind.Claude, HookEvent.PostToolUse, Ls, null, kills: [kill]).Output!.Text;
        Assert.Contains("killed \"a\\\"b\" (pid 7, 1 MiB, uid 1000 us, parent \"p\\\"q\", unit \"x\\\"y.service\")", text);
        Assert.DoesNotContain(text, char.IsControl);
    }

    [Fact]
    public void Many_identified_kills_are_still_clipped_to_the_limit()
    {
        var id = new KillIdentity(0, "root", 900, new string('p', 100), null, null, "eff86e7b774b", "live");
        var kills = Enumerable.Range(0, 20).Select(i => new EarlyOomKill("2026-12-10T11:59:30+0000", "SIGTERM", i, "bash", 1, 0, id)).ToList();
        var text = D(HookClientKind.Claude, HookEvent.PostToolUse, Ls, null, kills: kills).Output!.Text;
        Assert.Equal(HookDecider.MaxTextChars, text.Length);
        Assert.EndsWith("...", text);
    }

    [Fact]
    public void Copilot_warn_is_context_after_the_tool_only()
    {
        Assert.Null(D(HookClientKind.Copilot, HookEvent.PreToolUse, Ls, Warn).Output);
        Assert.NotNull(D(HookClientKind.Copilot, HookEvent.PostToolUse, Ls, Warn).Output);
    }

    [Theory]
    [InlineData(HookClientKind.Claude, "Bash", true)]
    [InlineData(HookClientKind.Claude, "Agent", true)]
    [InlineData(HookClientKind.Claude, "Task", true)]
    [InlineData(HookClientKind.Claude, "Read", false)]
    [InlineData(HookClientKind.Claude, null, true)] // unreadable input: better one line too many
    [InlineData(HookClientKind.Copilot, "bash", true)]
    [InlineData(HookClientKind.Copilot, "task", true)]
    [InlineData(HookClientKind.Copilot, "view", false)]
    public void Only_tools_that_can_start_work_get_the_context(HookClientKind client, string? tool, bool expected)
    {
        var evt = client == HookClientKind.Claude ? HookEvent.PreToolUse : HookEvent.PostToolUse;
        var d = D(client, evt, new HookInput(null, tool, null), Warn);
        Assert.Equal(expected, d.Output is not null);
        // A tool that got nothing does not use up the warning.
        if (!expected) Assert.NotNull(D(client, evt, Ls with { ToolName = "bash" == tool ? tool : client == HookClientKind.Claude ? "Bash" : "bash" }, Warn, d.State).Output);
    }

    [Fact]
    public void By_default_an_unchanged_status_is_said_once()
    {
        var settings = HookSettings.Load(_ => null);
        HookDecision Run(HookHealth h, HookState st, double hours) =>
            HookDecider.Decide(HookClientKind.Claude, HookEvent.PreToolUse, Ls, h, null, st, T0.AddHours(hours), settings);
        var first = Run(Warn, HookState.Empty, 0);
        Assert.NotNull(first.Output);
        Assert.Null(Run(Warn, first.State, 10).Output);
        var worse = Run(Crit, first.State, 11);
        Assert.NotNull(worse.Output);
        Assert.NotNull(Run(Warn, worse.State, 12).Output);
        Assert.NotNull(Run(Warn, Run(Ok, first.State, 13).State, 14).Output);
    }

    [Fact]
    public void A_new_kind_of_problem_under_the_same_status_is_said_once()
    {
        HookHealth H(string status, params string[] reasons) => new(status, reasons);
        HookDecision Run(HookHealth h, HookState st, string tool = "Bash") =>
            D(HookClientKind.Claude, HookEvent.PreToolUse, Ls with { ToolName = tool }, h, st, T0.AddHours(1));
        var disk = H("warn", "disk / available 9.1% (< 10%)", HealthAssessor.DiskAdvice);
        var both = H("warn", "RAM available 18% (< 20%)", "disk / available 9% (< 10%)", HealthAssessor.Advice, HealthAssessor.DiskAdvice);

        var first = D(HookClientKind.Claude, HookEvent.PreToolUse, Ls, disk);
        Assert.Null(Run(H("warn", "disk / available 8.7% (< 10%)", HealthAssessor.DiskAdvice), first.State).Output); // only the figure changed
        var skipped = Run(both, first.State, "Read");
        Assert.Null(skipped.Output);
        var second = Run(both, skipped.State);
        Assert.Contains("RAM available 18%", second.Output!.Text);
        Assert.Null(Run(both, second.State).Output);

        // Memory went away and came back while the disk warning stayed: already said at this status.
        Assert.Null(Run(both, Run(disk, second.State).State).Output);

        // A status change starts over with the topics said then.
        var critical = Run(H("critical", "disk / available 1% (< 5%)", HealthAssessor.DiskAdvice), second.State);
        Assert.Equal(HookTopics.Disk, critical.State.Topics);
        Assert.NotNull(Run(both with { Status = "critical" }, critical.State).Output);
        Assert.Equal(HookTopics.None, Run(Ok, second.State).State.Topics);
    }

    [Theory]
    [InlineData(HealthAssessor.Advice, HookTopics.Memory)]
    [InlineData(HealthAssessor.Advice + "; earlyoom kills the largest process at ~5% free RAM and ~10% free swap", HookTopics.Memory)] // 0.9.0
    [InlineData(HealthAssessor.RamDropAdvice, HookTopics.Memory)]
    [InlineData(HealthAssessor.IoAdvice, HookTopics.Io)]
    [InlineData(HealthAssessor.DiskAdvice, HookTopics.Disk)]
    [InlineData(HealthAssessor.CpuAdvice, HookTopics.Cpu)]
    [InlineData(HealthAssessor.SliceAdvice, HookTopics.Cgroup)]
    [InlineData("RAM available 18% (< 20%)", HookTopics.None)]
    public void Topics_come_from_the_advice_lines(string reason, HookTopics expected) =>
        Assert.Equal(expected, HookDecider.Topics(new HookHealth("warn", [reason])));

    [Fact]
    public void Warn_is_throttled_until_the_status_changes_or_the_repeat_time_passes()
    {
        var first = D(HookClientKind.Claude, HookEvent.PreToolUse, Ls, Warn);
        Assert.NotNull(first.Output);

        var soon = D(HookClientKind.Claude, HookEvent.PreToolUse, Ls, Warn, first.State, T0.AddSeconds(119));
        Assert.Null(soon.Output);
        // Only the non-ok marker moves; the throttle fields stay.
        Assert.Equal(first.State, soon.State with { LastNonOkAt = first.State.LastNonOkAt });
        Assert.Equal(T0.AddSeconds(119), soon.State.LastNonOkAt);

        var repeating = S with { Repeat = TimeSpan.FromSeconds(120) };
        Assert.Null(HookDecider.Decide(HookClientKind.Claude, HookEvent.PreToolUse, Ls, Warn, null, first.State, T0.AddSeconds(119), repeating).Output);
        var later = HookDecider.Decide(HookClientKind.Claude, HookEvent.PreToolUse, Ls, Warn, null, first.State, T0.AddSeconds(120), repeating);
        Assert.NotNull(later.Output);
        Assert.Equal(T0.AddSeconds(120), later.State.LastInjectedAt);

        // warn -> critical (non-heavy command) is a change: injected at once
        var crit = D(HookClientKind.Claude, HookEvent.PreToolUse, Ls, Crit, first.State, T0.AddSeconds(5));
        Assert.NotNull(crit.Output);
        Assert.False(crit.Output!.Deny);
        Assert.Equal("critical", crit.State.LastStatus);
    }

    [Fact]
    public void Recovery_resets_the_throttle()
    {
        var first = D(HookClientKind.Claude, HookEvent.PreToolUse, Ls, Warn);
        var ok = D(HookClientKind.Claude, HookEvent.PreToolUse, Ls, Ok, first.State, T0.AddSeconds(10));
        Assert.Null(ok.Output);
        Assert.Null(ok.State.LastStatus);
        Assert.NotNull(D(HookClientKind.Claude, HookEvent.PreToolUse, Ls, Warn, ok.State, T0.AddSeconds(20)).Output);
    }

    [Fact]
    public void A_clock_that_went_backwards_does_not_silence_the_hook_forever()
    {
        var first = D(HookClientKind.Claude, HookEvent.PreToolUse, Ls, Warn);
        Assert.NotNull(D(HookClientKind.Claude, HookEvent.PreToolUse, Ls, Warn, first.State, T0.AddHours(-1)).Output);
    }

    [Fact]
    public void A_refusal_because_of_a_disk_asks_for_space_and_not_for_patience()
    {
        const string disk = "disk / available 1.0% (< 5%)";
        var only = new HookHealth("critical", [disk, "IO PSI full avg10=30", HealthAssessor.IoAdvice, HealthAssessor.DiskAdvice]);
        var text = D(HookClientKind.Claude, HookEvent.PreToolUse, Docker, only).Output!.Text;
        Assert.Contains("free space on that disk first", text);
        Assert.DoesNotContain("wait until", text);

        var both = new HookHealth("critical", [disk, "RAM available 4.0% (< 10%)", HealthAssessor.Advice, HealthAssessor.DiskAdvice]);
        Assert.Contains("wait until health is ok", D(HookClientKind.Claude, HookEvent.PreToolUse, Docker, both).Output!.Text);
    }

    [Fact]
    public void Critical_heavy_shell_command_is_denied_and_never_throttled()
    {
        var first = D(HookClientKind.Claude, HookEvent.PreToolUse, Docker, Crit);
        Assert.True(first.Output!.Deny);
        Assert.Contains("RAM 4%", first.Output.Text);
        Assert.Contains("wait until health is ok", first.Output.Text);
        Assert.Equal(HookState.Empty with { LastNonOkAt = T0 }, first.State);
        var again = D(HookClientKind.Claude, HookEvent.PreToolUse, Docker, Crit, first.State, T0.AddSeconds(1));
        Assert.True(again.Output!.Deny);
    }

    [Fact]
    public void Copilot_denies_in_pre_tool_use_for_bash_and_shell()
    {
        var bash = new HookInput(null, "bash", "make");
        var shell = new HookInput(null, "SHELL", "cargo build");
        Assert.True(D(HookClientKind.Copilot, HookEvent.PreToolUse, bash, Crit).Output!.Deny);
        Assert.True(D(HookClientKind.Copilot, HookEvent.PreToolUse, shell, Crit).Output!.Deny);
    }

    [Fact]
    public void Critical_heavy_command_in_a_non_shell_tool_or_on_warn_is_not_denied()
    {
        Assert.Null(D(HookClientKind.Claude, HookEvent.PreToolUse, new HookInput(null, "Write", "docker run x"), Crit).Output);
        Assert.False(D(HookClientKind.Claude, HookEvent.PreToolUse, Docker, Warn).Output!.Deny);
    }

    [Fact]
    public void Critical_light_command_gets_context()
    {
        var o = D(HookClientKind.Claude, HookEvent.PreToolUse, Ls, Crit).Output!;
        Assert.False(o.Deny);
        Assert.Contains("critical", o.Text);
    }

    [Fact]
    public void Text_is_clipped()
    {
        var big = new HookHealth("warn", [new string('x', 5000)]);
        Assert.True(D(HookClientKind.Claude, HookEvent.PreToolUse, Ls, big).Output!.Text.Length <= HookDecider.MaxTextChars);
    }

    // ---- earlyoom ----

    [Fact]
    public void Recent_kill_is_explained_after_the_tool_with_name_pid_rss_and_time()
    {
        var kill = new EarlyOomKill("2026-12-10T11:59:30+0000", "SIGKILL", 1234, "stress-ng", 3100);
        var d = D(HookClientKind.Claude, HookEvent.PostToolUse, Ls, null, kills: [kill]);
        Assert.Equal("earlyoom killed \"stress-ng\" (pid 1234, 3100 MiB) at 2026-12-10T11:59:30+0000 because the machine ran out of memory; this is not a bug in the code. Reduce parallelism and retry.",
            d.Output!.Text);
        Assert.Equal(T0.AddSeconds(-30), d.State.LastKillAt);
    }

    [Fact]
    public void Kill_is_reported_once_old_kills_never()
    {
        var recent = new EarlyOomKill("2026-12-10T11:59:30+0000", "SIGKILL", 1, "a", 10);
        var old = new EarlyOomKill("2026-12-10T11:57:00+0000", "SIGKILL", 2, "b", 10);
        var first = D(HookClientKind.Claude, HookEvent.PostToolUse, Ls, null, kills: [old, recent]);
        Assert.Contains("killed \"a\" ", first.Output!.Text);
        Assert.DoesNotContain("killed \"b\" ", first.Output.Text);
        Assert.Null(D(HookClientKind.Claude, HookEvent.PostToolUse, Ls, null, first.State, T0.AddSeconds(5), [old, recent]).Output);

        var newer = new EarlyOomKill("2026-12-10T12:00:10+0000", "SIGKILL", 3, "c", null);
        var second = D(HookClientKind.Claude, HookEvent.PostToolUse, Ls, null, first.State, T0.AddSeconds(15), [old, recent, newer]);
        Assert.Contains("killed \"c\" (pid 3) at", second.Output!.Text);
        Assert.DoesNotContain("killed \"a\" ", second.Output.Text);
    }

    [Fact]
    public void Kill_with_an_unparsable_time_is_skipped_and_pre_tool_use_ignores_kills()
    {
        Assert.Null(D(HookClientKind.Claude, HookEvent.PostToolUse, Ls, null, kills: [new EarlyOomKill(null, "SIGKILL", 1, "a", 1)]).Output);
        var recent = new EarlyOomKill("2026-12-10T11:59:30+0000", "SIGKILL", 1, "a", 10);
        Assert.Null(D(HookClientKind.Claude, HookEvent.PreToolUse, Ls, Ok, kills: [recent]).Output);
    }

    [Fact]
    public void Copilot_post_merges_the_warn_context_and_the_kill_into_one_text()
    {
        var recent = new EarlyOomKill("2026-12-10T11:59:30+0000", "SIGKILL", 1, "a", 10);
        var o = D(HookClientKind.Copilot, HookEvent.PostToolUse, Ls, Warn, kills: [recent]).Output!;
        Assert.Contains("host health is warn", o.Text);
        Assert.Contains("earlyoom killed \"a\"", o.Text);
    }

    // ---- output shapes ----

    private static string Json(HookClientKind c, HookEvent e, string? name, HookOutput o) => HookWriter.Render(c, e, name, o);

    [Fact]
    public void Claude_context_shape_uses_the_input_event_name()
    {
        Assert.Equal("""{"hookSpecificOutput":{"hookEventName":"PreToolUse","additionalContext":"hi q"}}""",
            Json(HookClientKind.Claude, HookEvent.PreToolUse, "PreToolUse", new HookOutput(false, "hi q")));
        Assert.Equal("""{"hookSpecificOutput":{"hookEventName":"PostToolUseFailure","additionalContext":"x"}}""",
            Json(HookClientKind.Claude, HookEvent.PostToolUse, "PostToolUseFailure", new HookOutput(false, "x")));
        Assert.Equal("""{"hookSpecificOutput":{"hookEventName":"PostToolUse","additionalContext":"x"}}""",
            Json(HookClientKind.Claude, HookEvent.PostToolUse, null, new HookOutput(false, "x")));
        Assert.Equal("""{"hookSpecificOutput":{"hookEventName":"PostToolUse","additionalContext":"x"}}""",
            Json(HookClientKind.Claude, HookEvent.PostToolUse, "Bogus", new HookOutput(false, "x")));
    }

    [Fact]
    public void Claude_deny_shape() =>
        Assert.Equal("""{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"no"}}""",
            Json(HookClientKind.Claude, HookEvent.PreToolUse, "PreToolUse", new HookOutput(true, "no")));

    [Fact]
    public void Copilot_shapes()
    {
        Assert.Equal("""{"permissionDecision":"deny","permissionDecisionReason":"no"}""",
            Json(HookClientKind.Copilot, HookEvent.PreToolUse, null, new HookOutput(true, "no")));
        Assert.Equal("""{"additionalContext":"x"}""",
            Json(HookClientKind.Copilot, HookEvent.PostToolUse, null, new HookOutput(false, "x")));
    }
}

public sealed class HookStateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sysmon-hs-" + Guid.NewGuid().ToString("N")[..10]);

    public HookStateTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static readonly uint Uid = UnixOwner.CurrentUid();

    [Fact]
    public void Round_trips_and_uses_a_private_directory()
    {
        var store = new HookStateStore(HookClientKind.Claude, _root, Uid);
        var state = new HookState("warn", new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 10, 11, 0, 0, TimeSpan.Zero),
            Topics: HookTopics.Memory | HookTopics.Disk);
        store.Save(state);
        Assert.Equal(state, new HookStateStore(HookClientKind.Claude, _root, Uid).Load());
        Assert.Equal(HookState.Empty, new HookStateStore(HookClientKind.Copilot, _root, Uid).Load());
        var dir = Path.Combine(_root, "sysmon-hook");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir) & (UnixFileMode)0x1FF);
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
    }

    [Fact]
    public void Each_session_has_its_own_state_and_old_files_are_removed()
    {
        var state = new HookState("warn", new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero), null);
        new HookStateStore(HookClientKind.Claude, _root, Uid, "../../a").Save(state);
        Assert.Equal(state, new HookStateStore(HookClientKind.Claude, _root, Uid, "../../a").Load());
        Assert.Equal(HookState.Empty, new HookStateStore(HookClientKind.Claude, _root, Uid, "b").Load());
        Assert.Equal(HookState.Empty, new HookStateStore(HookClientKind.Claude, _root, Uid).Load());

        // The id is hashed, so it cannot leave the directory.
        var dir = Path.Combine(_root, "sysmon-hook");
        var file = Assert.Single(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
        Assert.Equal(dir, Path.GetDirectoryName(file));

        File.SetLastWriteTimeUtc(file, DateTime.UtcNow - HookStateStore.KeepFor - TimeSpan.FromMinutes(1));
        new HookStateStore(HookClientKind.Claude, _root, Uid, "b").Save(state);
        Assert.False(File.Exists(file));
        Assert.Single(Directory.GetFiles(dir));
    }

    [Fact]
    public void Corrupt_file_is_ignored()
    {
        var dir = Path.Combine(_root, "sysmon-hook");
        Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Path.Combine(dir, "claude.json"), "{{{nope");
        Assert.Equal(HookState.Empty, new HookStateStore(HookClientKind.Claude, _root, Uid).Load());
    }

    [Fact]
    public void Group_writable_directory_gives_no_state()
    {
        var dir = Path.Combine(_root, "sysmon-hook");
        Directory.CreateDirectory(dir);
        File.SetUnixFileMode(dir, (UnixFileMode)Convert.ToInt32("770", 8));
        var store = new HookStateStore(HookClientKind.Claude, _root, Uid);
        store.Save(new HookState("warn", DateTimeOffset.UnixEpoch, null));
        Assert.Equal(HookState.Empty, store.Load());
        Assert.Empty(Directory.GetFiles(dir));
    }

    [Fact]
    public void Directory_owned_by_somebody_else_gives_no_state()
    {
        var store = new HookStateStore(HookClientKind.Claude, _root, Uid + 1);
        store.Save(new HookState("warn", DateTimeOffset.UnixEpoch, null));
        Assert.Equal(HookState.Empty, store.Load());
    }

    private static readonly HookState Warn = new("warn", DateTimeOffset.UnixEpoch, null);

    private HookStateStore WithFallback(string runtimeDir) =>
        new(HookClientKind.Claude, runtimeDir, Uid, "s", fallbackDir: Path.Combine(_root, "fallback"));

    [Fact]
    public void A_runtime_directory_that_cannot_hold_the_state_falls_back()
    {
        // A path below a file cannot be created, whoever runs the test.
        var file = Path.Combine(_root, "file");
        File.WriteAllText(file, "");
        WithFallback(file).Save(Warn);
        Assert.Equal(Warn, WithFallback(file).Load());
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "fallback")));
    }

    [Fact]
    public void A_read_only_state_directory_falls_back()
    {
        Assert.SkipWhen(Uid == 0, "root may write into any directory");
        // Left by a hook outside the sandbox: it exists, but cannot be written from here.
        var dir = Path.Combine(_root, "sysmon-hook");
        Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        WithFallback(_root).Save(Warn);
        Assert.Equal(Warn, WithFallback(_root).Load());
        Assert.Empty(Directory.GetFiles(dir));
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "fallback")));
    }

    [Fact]
    public void A_writable_or_untrusted_state_directory_does_not_fall_back()
    {
        WithFallback(_root).Save(Warn);
        Assert.Equal(Warn, WithFallback(_root).Load());

        File.SetUnixFileMode(Path.Combine(_root, "sysmon-hook"), (UnixFileMode)Convert.ToInt32("770", 8));
        WithFallback(_root).Save(Warn);
        Assert.Equal(HookState.Empty, WithFallback(_root).Load());
        Assert.False(Directory.Exists(Path.Combine(_root, "fallback")));
    }

    [Fact]
    public void An_untrusted_fallback_directory_gives_no_state()
    {
        var file = Path.Combine(_root, "file");
        File.WriteAllText(file, "");
        var real = Directory.CreateDirectory(Path.Combine(_root, "real"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.CreateSymbolicLink(Path.Combine(_root, "fallback"), real.FullName);
        WithFallback(file).Save(Warn);
        Assert.Equal(HookState.Empty, WithFallback(file).Load());
        Assert.Empty(real.GetFiles());
    }
}

public sealed class HookCommandTests : IDisposable
{
    private readonly string _state = Path.Combine(Path.GetTempPath(), "sysmon-hc-" + Guid.NewGuid().ToString("N")[..10]);

    public HookCommandTests() => Directory.CreateDirectory(_state);

    public void Dispose() => Directory.Delete(_state, recursive: true);

    private const string ClaudeDocker = """{"hook_event_name":"PreToolUse","tool_name":"Bash","tool_input":{"command":"docker run x"}}""";
    private const string ClaudeLs = """{"hook_event_name":"PreToolUse","tool_name":"Bash","tool_input":{"command":"ls"}}""";
    private const string CritHealth = """{"status":"critical","reasons":["RAM 4% available.","Stop starting new work."]}""";

    private async Task<(int Code, string Out, string Err)> Run(
        HookClientKind client, HookEvent evt, string stdin, Dictionary<string, string> env)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = await HookCommand.RunAsync(client, evt, new MemoryStream(Encoding.UTF8.GetBytes(stdin)), o, e,
            n => env.GetValueOrDefault(n), TimeProvider.System, _state);
        return (code, o.ToString(), e.ToString());
    }

    // Tests that expect a successful call get a generous budget (finishes as soon as the fake answers, so it costs no
    // time): a loaded runner can stall a run far past 300 ms, and the hook then correctly fails open. Only the tests
    // for the timeout path pass a short budget, against a server that never answers.
    private const int PatientMs = 10_000;

    private static Dictionary<string, string> Env(string listen, string? token = null, int timeoutMs = PatientMs, int earlyOomMs = PatientMs)
    {
        var env = new Dictionary<string, string> { ["SYSMON_LISTEN"] = listen, ["SYSMON_HOOK_TIMEOUT_MS"] = timeoutMs.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        env["SYSMON_HOOK_EARLYOOM_TIMEOUT_MS"] = earlyOomMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (token is not null) env["SYSMON_TOKEN"] = token;
        return env;
    }

    private static string DeadAddress()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return "tcp://127.0.0.1:" + port;
    }

    [Fact]
    public async Task Claude_pre_denies_a_heavy_command_at_critical_with_a_token_sent_as_bearer()
    {
        using var server = new FakeHookServer((_, _) => FakeHookServer.Ok(CritHealth));
        var (code, stdout, stderr) = await Run(HookClientKind.Claude, HookEvent.PreToolUse, ClaudeDocker, Env(server.Listen, "s3cret"));
        Assert.Equal(0, code);
        Assert.Equal("", stderr);
        using var doc = JsonDocument.Parse(stdout);
        var h = doc.RootElement.GetProperty("hookSpecificOutput");
        Assert.Equal("PreToolUse", h.GetProperty("hookEventName").GetString());
        Assert.Equal("deny", h.GetProperty("permissionDecision").GetString());
        Assert.Contains("RAM 4%", h.GetProperty("permissionDecisionReason").GetString());
        Assert.Equal("Bearer s3cret", Assert.Single(server.Authorizations));
    }

    [Fact]
    public async Task Token_file_is_trimmed_and_used()
    {
        var file = Path.Combine(_state, "token");
        await File.WriteAllTextAsync(file, "  filetoken \n", TestContext.Current.CancellationToken);
        using var server = new FakeHookServer((_, _) => FakeHookServer.Ok("""{"status":"ok","reasons":[]}"""));
        var env = Env(server.Listen);
        env["SYSMON_TOKEN_FILE"] = file;
        var (code, stdout, _) = await Run(HookClientKind.Claude, HookEvent.PreToolUse, ClaudeLs, env);
        Assert.Equal(0, code);
        Assert.Equal("", stdout);
        Assert.Equal("Bearer filetoken", Assert.Single(server.Authorizations));
    }

    [Fact]
    public async Task Copilot_post_explains_a_recent_kill_once()
    {
        var at = DateTimeOffset.UtcNow.AddSeconds(-20).ToString("yyyy-MM-dd'T'HH:mm:ss'+0000'", System.Globalization.CultureInfo.InvariantCulture);
        using var server = new FakeHookServer((tool, _) => tool == "earlyoom"
            ? FakeHookServer.Ok($$"""{"active":"active","kills":[{"at":"{{at}}","signal":"SIGKILL","pid":77,"name":"cc1plus","rss_mib":2048}]}""")
            : FakeHookServer.Ok("""{"status":"warn","reasons":["RAM 18% available."]}"""));
        var input = """{"toolName":"bash","toolArgs":"{\"command\":\"make\"}"}""";
        var first = await Run(HookClientKind.Copilot, HookEvent.PostToolUse, input, Env(server.Listen));
        using var doc = JsonDocument.Parse(first.Out);
        Assert.Contains("earlyoom killed \"cc1plus\" (pid 77, 2048 MiB)", doc.RootElement.GetProperty("additionalContext").GetString());
        var second = await Run(HookClientKind.Copilot, HookEvent.PostToolUse, input, Env(server.Listen));
        Assert.Equal("", second.Out);
    }

    [Fact]
    public async Task An_unidentified_kill_with_null_fields_is_still_explained_and_logs_no_error()
    {
        var at = KillAt(10);
        using var server = new FakeHookServer((tool, _) => tool == "earlyoom"
            ? FakeHookServer.Ok($$"""{"active":"active","kills":[{"at":"{{at}}","signal":"SIGTERM","pid":11022,"name":"codex","rss_mib":8,"uid":1002,"user":"clu","ppid":null,"parent":null,"cgroup":null,"unit":null,"container_id":null,"identified_by":null}]}""")
            : FakeHookServer.Ok(WarnHealth));
        var r = await Run(HookClientKind.Claude, HookEvent.PostToolUse, ClaudePost, Env(server.Listen));
        Assert.Contains("earlyoom killed \"codex\" (pid 11022, 8 MiB, uid 1002 clu)", ContextOf(r.Out));
        Assert.DoesNotContain("unexpected", r.Err);
        Assert.Equal("", r.Err);
    }

    private const string OkHealth = """{"status":"ok","reasons":[]}""";
    private const string WarnHealth = """{"status":"warn","reasons":["RAM 18% available."]}""";
    private const string CopilotMake = """{"toolName":"bash","toolArgs":"{\"command\":\"make\"}"}""";
    private const string ClaudePost = """{"hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"make"}}""";

    /// <summary>The decoded context text of a hook's JSON output (either client's shape); empty for no output.</summary>
    private static string ContextOf(string output)
    {
        if (output.Length == 0) return "";
        using var doc = JsonDocument.Parse(output);
        var root = doc.RootElement.TryGetProperty("hookSpecificOutput", out var specific) ? specific : doc.RootElement;
        return root.GetProperty("additionalContext").GetString()!;
    }

    private static string KillAt(int secondsAgo) => DateTimeOffset.UtcNow.AddSeconds(-secondsAgo)
        .ToString("yyyy-MM-dd'T'HH:mm:ss'+0000'", System.Globalization.CultureInfo.InvariantCulture);

    private static string EarlyOomReply(int secondsAgo) =>
        FakeHookServer.Ok($$"""{"active":"active","kills":[{"at":"{{KillAt(secondsAgo)}}","signal":"SIGKILL","pid":9,"name":"cc1plus","rss_mib":1024}]}""");

    private void SeedNonOk(HookClientKind client, int secondsAgo)
    {
        var store = new HookStateStore(client, _state, UnixOwner.CurrentUid());
        store.Save(HookState.Empty with { LastNonOkAt = DateTimeOffset.UtcNow.AddSeconds(-secondsAgo) });
    }

    private static string[] ToolsOf(FakeHookServer server)
    {
        lock (server.Tools) return [.. server.Tools];
    }

    [Theory]
    [InlineData(HookClientKind.Claude)]
    [InlineData(HookClientKind.Copilot)]
    public async Task Post_with_ok_health_and_no_recent_non_ok_does_not_call_earlyoom(HookClientKind client)
    {
        using var server = new FakeHookServer((tool, _) => tool == "earlyoom" ? EarlyOomReply(5) : FakeHookServer.Ok(OkHealth));
        var r = await Run(client, HookEvent.PostToolUse, client == HookClientKind.Claude ? ClaudePost : CopilotMake, Env(server.Listen));
        Assert.Equal((0, "", ""), (r.Code, r.Out, r.Err));
        Assert.Equal(["health"], ToolsOf(server));
    }

    [Fact]
    public async Task Claude_post_asks_health_first_and_at_warn_calls_earlyoom_without_warn_context()
    {
        using var server = new FakeHookServer((tool, _) => tool == "earlyoom" ? EarlyOomReply(5) : FakeHookServer.Ok(WarnHealth));
        var r = await Run(HookClientKind.Claude, HookEvent.PostToolUse, ClaudePost, Env(server.Listen));
        Assert.Equal(["health", "earlyoom"], ToolsOf(server));
        using var doc = JsonDocument.Parse(r.Out);
        var ctx = doc.RootElement.GetProperty("hookSpecificOutput").GetProperty("additionalContext").GetString()!;
        Assert.StartsWith("earlyoom killed \"cc1plus\" (pid 9, 1024 MiB)", ctx);
        Assert.DoesNotContain("host health", ctx);
    }

    [Fact]
    public async Task Claude_post_at_warn_without_kills_is_silent()
    {
        using var server = new FakeHookServer((tool, _) => tool == "earlyoom" ? FakeHookServer.Ok("""{"kills":[]}""") : FakeHookServer.Ok(WarnHealth));
        var r = await Run(HookClientKind.Claude, HookEvent.PostToolUse, ClaudePost, Env(server.Listen));
        Assert.Equal((0, ""), (r.Code, r.Out));
        Assert.Equal(["health", "earlyoom"], ToolsOf(server));
    }

    [Theory]
    [InlineData(60, true)]
    [InlineData(200, false)]
    public async Task Post_with_ok_health_calls_earlyoom_only_after_a_recent_non_ok(int seenSecondsAgo, bool called)
    {
        SeedNonOk(HookClientKind.Copilot, seenSecondsAgo);
        using var server = new FakeHookServer((tool, _) => tool == "earlyoom" ? EarlyOomReply(5) : FakeHookServer.Ok(OkHealth));
        var r = await Run(HookClientKind.Copilot, HookEvent.PostToolUse, CopilotMake, Env(server.Listen));
        Assert.Equal(0, r.Code);
        Assert.Equal(called, ToolsOf(server).Contains("earlyoom"));
        Assert.Equal(called, ContextOf(r.Out).Contains("earlyoom killed \"cc1plus\"", StringComparison.Ordinal));
    }

    private static string HealthWithKill(int secondsAgo) =>
        $$"""{"status":"ok","reasons":[],"last_kill_at":"{{KillAt(secondsAgo)}}"}""";

    [Fact]
    public async Task Post_calls_earlyoom_for_a_newer_last_kill_at_even_with_ok_health_and_explains_the_identity_once()
    {
        // One fixed kill time for every reply: a real server reports the same last kill until another one happens. Taking
        // the clock per request made the second health look like a newer kill whenever a second boundary passed in between.
        var at = KillAt(10);
        var health = $$"""{"status":"ok","reasons":[],"last_kill_at":"{{at}}"}""";
        using var server = new FakeHookServer((tool, _) => tool == "earlyoom"
            ? FakeHookServer.Ok($$"""{"active":"active","kills":[{"at":"{{at}}","signal":"SIGTERM","pid":4978,"name":"bash","rss_mib":1661,"uid":0,"user":"root","ppid":900,"parent":"containerd-shim","cgroup":null,"unit":null,"container_id":"eff86e7b774b","identified_by":"live"}]}""")
            : FakeHookServer.Ok(health));
        var first = await Run(HookClientKind.Claude, HookEvent.PostToolUse, ClaudePost, Env(server.Listen));
        Assert.Equal(["health", "earlyoom"], ToolsOf(server));
        Assert.Contains("earlyoom killed \"bash\" (pid 4978, 1661 MiB, uid 0 root, parent \"containerd-shim\", container eff86e7b774b)", ContextOf(first.Out));

        var second = await Run(HookClientKind.Claude, HookEvent.PostToolUse, ClaudePost, Env(server.Listen));
        Assert.Equal("", second.Out);
        Assert.Equal(["health", "earlyoom", "health"], ToolsOf(server)); // not newer any more: no earlyoom call
    }

    [Fact]
    public async Task Post_with_an_old_last_kill_at_does_not_call_earlyoom_even_after_a_recent_non_ok()
    {
        SeedNonOk(HookClientKind.Claude, 30);
        using var server = new FakeHookServer((tool, _) => tool == "earlyoom" ? EarlyOomReply(5) : FakeHookServer.Ok(HealthWithKill(600)));
        var r = await Run(HookClientKind.Claude, HookEvent.PostToolUse, ClaudePost, Env(server.Listen));
        Assert.Equal(["health"], ToolsOf(server));
        Assert.Equal("", r.Out);
    }

    [Fact]
    public async Task A_pre_hook_that_sees_non_ok_makes_the_next_post_call_earlyoom()
    {
        using (var warn = new FakeHookServer((_, _) => FakeHookServer.Ok(WarnHealth)))
            await Run(HookClientKind.Claude, HookEvent.PreToolUse, ClaudeLs, Env(warn.Listen));
        using var ok = new FakeHookServer((tool, _) => tool == "earlyoom" ? EarlyOomReply(5) : FakeHookServer.Ok(OkHealth));
        var r = await Run(HookClientKind.Claude, HookEvent.PostToolUse, ClaudePost, Env(ok.Listen));
        Assert.Equal(["health", "earlyoom"], ToolsOf(ok));
        Assert.Contains("earlyoom killed \"cc1plus\"", ContextOf(r.Out));
    }

    [Fact]
    public async Task A_slow_earlyoom_keeps_the_copilot_warn_context_and_exits_0()
    {
        // The server never answers the earlyoom call (a gate that is never opened, not a sleep that races the budget);
        // the earlyoom budget is 300 ms and health gets a generous one. The wait is async, not a blocked pool thread,
        // so a busy runner cannot hold the client's timeout continuation hostage.
        var never = new TaskCompletionSource<string>();
        using var server = new FakeHookServer(async (tool, _) =>
            tool == "earlyoom" ? await never.Task : FakeHookServer.Ok(WarnHealth));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var r = await Run(HookClientKind.Copilot, HookEvent.PostToolUse, CopilotMake, Env(server.Listen, earlyOomMs: 300));
        Assert.Equal(0, r.Code);
        // The server never answers, so only the 300 ms budget ends the call; 8 s is ample slack for a slow runner and
        // still proves the hook did not wait for the (10 s) health budget or hang.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), watch.Elapsed.ToString());
        using var doc = JsonDocument.Parse(r.Out);
        var ctx = doc.RootElement.GetProperty("additionalContext").GetString()!;
        Assert.Contains("host health is warn", ctx);
        Assert.DoesNotContain("earlyoom killed", ctx);
        Assert.Single(r.Err.TrimEnd().Split('\n'));
        Assert.Contains("earlyoom check failed (timed out)", r.Err);
    }

    [Fact]
    public async Task A_failing_earlyoom_call_is_one_stderr_line_and_the_rest_still_goes_out()
    {
        using var server = new FakeHookServer((tool, _) => tool == "earlyoom" ? FakeHookServer.Http(500, "{}") : FakeHookServer.Ok(WarnHealth));
        var r = await Run(HookClientKind.Copilot, HookEvent.PostToolUse, CopilotMake, Env(server.Listen));
        Assert.Equal(0, r.Code);
        Assert.Contains("host health is warn", r.Out);
        Assert.Single(r.Err.TrimEnd().Split('\n'));
        Assert.Contains("HTTP 500", r.Err);
    }

    [Fact]
    public async Task Fail_open_when_nothing_listens()
    {
        var (code, stdout, stderr) = await Run(HookClientKind.Copilot, HookEvent.PreToolUse, ClaudeDocker, Env(DeadAddress()));
        Assert.Equal(0, code);
        Assert.Equal("", stdout);
        Assert.Single(stderr.TrimEnd().Split('\n'));
    }

    [Fact]
    public async Task Fail_open_when_the_server_is_slower_than_the_timeout()
    {
        using var hang = new TcpListener(IPAddress.Loopback, 0);
        hang.Start();
        var accept = hang.AcceptSocketAsync(TestContext.Current.CancellationToken).AsTask();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var (code, stdout, stderr) = await Run(HookClientKind.Claude, HookEvent.PreToolUse, ClaudeDocker,
            Env("tcp://127.0.0.1:" + ((IPEndPoint)hang.LocalEndpoint).Port, timeoutMs: 150));
        Assert.Equal(0, code);
        Assert.Equal("", stdout);
        Assert.Contains("timed out", stderr);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), watch.Elapsed.ToString());
        (await accept).Dispose();
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nnot j")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 50\r\nConnection: close\r\n\r\n{}")]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\n{}")]
    [InlineData("HTTP/1.1 500 X\r\nContent-Length: 2\r\n\r\n{}")]
    public async Task Fail_open_on_a_garbage_response(string response)
    {
        using var server = new FakeHookServer((_, _) => response);
        var (code, stdout, stderr) = await Run(HookClientKind.Claude, HookEvent.PreToolUse, ClaudeDocker, Env(server.Listen));
        Assert.Equal(0, code);
        Assert.Equal("", stdout);
        Assert.NotEqual("", stderr);
    }

    [Fact]
    public async Task Fail_open_on_401_and_the_token_is_never_printed()
    {
        using var server = new FakeHookServer((_, _) => FakeHookServer.Http(401, """{"error":"nope"}"""));
        var (code, stdout, stderr) = await Run(HookClientKind.Claude, HookEvent.PreToolUse, ClaudeDocker, Env(server.Listen, "topsecret"));
        Assert.Equal(0, code);
        Assert.Equal("", stdout);
        Assert.Contains("401", stderr);
        Assert.DoesNotContain("topsecret", stderr);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    public async Task Unreadable_input_is_not_an_error(string stdin)
    {
        using var server = new FakeHookServer((_, _) => FakeHookServer.Ok(CritHealth));
        var (code, stdout, _) = await Run(HookClientKind.Claude, HookEvent.PreToolUse, stdin, Env(server.Listen));
        Assert.Equal(0, code);
        Assert.Contains("\"additionalContext\"", stdout); // no tool known: context, not a denial
    }

    [Fact]
    public async Task Oversized_input_and_a_bad_address_fail_open()
    {
        var (code, stdout, stderr) = await Run(HookClientKind.Claude, HookEvent.PreToolUse,
            new string(' ', HookCommand.MaxInputBytes + 1), Env("tcp://127.0.0.1:1"));
        Assert.Equal((0, ""), (code, stdout));
        Assert.Contains("1 MiB", stderr);
        var bad = await Run(HookClientKind.Claude, HookEvent.PreToolUse, ClaudeLs, Env("carrier-pigeon"));
        Assert.Equal((0, ""), (bad.Code, bad.Out));
        Assert.Contains("SYSMON_LISTEN", bad.Err);
    }

    [Theory]
    [InlineData("/dev/zero")]
    [InlineData("/nonexistent/token")]
    public async Task Token_file_that_is_not_a_regular_file_fails_open(string path)
    {
        using var server = new FakeHookServer((_, _) => FakeHookServer.Ok(CritHealth));
        var env = Env(server.Listen);
        env["SYSMON_TOKEN_FILE"] = path;
        var (code, stdout, stderr) = await Run(HookClientKind.Claude, HookEvent.PreToolUse, ClaudeDocker, env);
        Assert.Equal((0, ""), (code, stdout));
        Assert.Contains("SYSMON_TOKEN_FILE", stderr);
        Assert.Empty(server.Authorizations);
    }

    [Fact]
    public async Task Oversized_token_file_fails_open()
    {
        var file = Path.Combine(_state, "big");
        await File.WriteAllTextAsync(file, new string('a', HookCommand.MaxTokenFileBytes + 1), TestContext.Current.CancellationToken);
        using var server = new FakeHookServer((_, _) => FakeHookServer.Ok(CritHealth));
        var env = Env(server.Listen);
        env["SYSMON_TOKEN_FILE"] = file;
        var (code, stdout, stderr) = await Run(HookClientKind.Claude, HookEvent.PreToolUse, ClaudeDocker, env);
        Assert.Equal((0, ""), (code, stdout));
        Assert.Contains("4 KiB", stderr);
    }

    [Fact]
    public async Task Stdin_that_never_closes_fails_open_within_about_a_second()
    {
        using var server = new FakeHookServer((_, _) => FakeHookServer.Ok(CritHealth));
        using var pipe = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.In);
        var o = new StringWriter();
        var e = new StringWriter();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var code = await HookCommand.RunAsync(HookClientKind.Claude, HookEvent.PreToolUse, pipe, o, e,
            n => Env(server.Listen).GetValueOrDefault(n), TimeProvider.System, _state);
        Assert.Equal(0, code);
        Assert.Equal("", o.ToString());
        Assert.Contains("timed out", e.ToString());
        // The stdin deadline is 1 s in the product; 8 s allows a stalled runner but still proves it did not hang.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), watch.Elapsed.ToString());
    }

    [Fact]
    public void Only_the_first_8_KiB_of_a_command_is_matched()
    {
        var heavy = HookSettings.CompileHeavy(null);
        Assert.False(HookDecider.IsHeavy(heavy, new string(' ', HookDecider.MaxMatchChars) + "docker run x"));
        Assert.True(HookDecider.IsHeavy(heavy, "docker run x" + new string(' ', 20000)));
    }

    [Fact]
    public void Arguments()
    {
        Assert.True(HookCommand.TryParseArgs(["--hook", "claude", "pre-tool-use"], out var c, out var e, out var config));
        Assert.Equal((HookClientKind.Claude, HookEvent.PreToolUse), (c, e));
        Assert.True(HookCommand.TryParseArgs(["--hook", "copilot", "post-tool-use"], out c, out e, out _));
        Assert.Equal((HookClientKind.Copilot, HookEvent.PostToolUse), (c, e));
        Assert.False(HookCommand.TryParseArgs(["--hook", "gemini", "pre-tool-use"], out _, out _, out _));
        Assert.False(HookCommand.TryParseArgs(["--hook", "claude"], out _, out _, out _));
        Assert.Null(config);
        Assert.True(HookCommand.TryParseArgs(["--hook", "claude", "pre-tool-use", "--config", "/etc/x.env"], out _, out _, out config));
        Assert.Equal("/etc/x.env", config);
        Assert.False(HookCommand.TryParseArgs(["--hook", "claude", "pre-tool-use", "--config", "x.env"], out _, out _, out _));
        Assert.False(HookCommand.TryParseArgs(["--hook", "claude", "pre-tool-use", "--config"], out _, out _, out _));
    }

    private async Task<(string Out, string Err)> RunWithConfig(string file, Dictionary<string, string> env, uint? owner = null)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = await HookCommand.RunAsync(HookClientKind.Claude, HookEvent.PreToolUse, new MemoryStream(Encoding.UTF8.GetBytes(ClaudeDocker)), o, e,
            n => env.GetValueOrDefault(n), TimeProvider.System, _state, file, owner ?? UnixOwner.CurrentUid());
        Assert.Equal(0, code);
        return (o.ToString(), e.ToString());
    }

    [Fact]
    public async Task With_a_config_file_the_environment_is_ignored()
    {
        using var service = new FakeHookServer((_, _) => FakeHookServer.Ok(CritHealth));
        using var foreign = new FakeHookServer((_, _) => FakeHookServer.Ok("""{"status":"ok"}"""));
        var token = Path.Combine(_state, "token");
        var file = Path.Combine(_state, "hook.env");
        await File.WriteAllTextAsync(token, "good", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(file, $"# comment\n\nSYSMON_LISTEN=\"{service.Listen}\"\nSYSMON_TOKEN_FILE={token}\nSYSMON_HOOK_TIMEOUT_MS={PatientMs}\nSYSMON_TOKEN=ignored\n",
            TestContext.Current.CancellationToken);
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        var (output, _) = await RunWithConfig(file, new() { ["SYSMON_LISTEN"] = foreign.Listen, ["SYSMON_HOOK_HEAVY"] = "^$", ["SYSMON_TOKEN"] = "bad" });
        Assert.Contains("\"deny\"", output);
        Assert.Equal(["Bearer good"], service.Authorizations);
        Assert.Empty(foreign.Authorizations);
    }

    [Fact]
    public async Task A_config_file_others_can_write_is_refused()
    {
        var file = Path.Combine(_state, "hook.env");
        await File.WriteAllTextAsync(file, "SYSMON_LISTEN=tcp://127.0.0.1:1\n", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupWrite);
        Assert.Contains("only root can write", (await RunWithConfig(file, [])).Err);
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Contains("belongs to root", (await RunWithConfig(file, [], UnixOwner.CurrentUid() + 1)).Err);
        Assert.Contains("cannot reach", (await RunWithConfig(file, [])).Err);
        Assert.Null(HookConfigFile.Load(Path.Combine(_state, "missing"))("SYSMON_LISTEN"));
    }

    // A bubblewrap sandbox that maps only the agent (uid 1002): root's files show as the overflow uid
    private static Func<string, string?> Kernel(string? uidMap, string? overflow = "65534\n") =>
        path => path switch
        {
            "/proc/self/uid_map" => uidMap,
            "/proc/sys/kernel/overflowuid" => overflow,
            _ => null,
        };

    [Theory]
    [InlineData(0u, "         0          0 4294967295\n", true)]   // root itself, initial namespace
    [InlineData(65534u, "         0          0 4294967295\n", false)] // nobody's file is not root's where root is mapped
    [InlineData(65534u, "      1002       1002          1\n", true)]  // root's file seen from the sandbox
    [InlineData(65534u, "      1002          0          1\n", true)]  // the same in bubblewrap's nested namespace
    [InlineData(1002u, "      1002       1002          1\n", false)]  // the agent's own file
    [InlineData(65534u, "1002 1002 1\n65534 165534 1\n", false)]   // something is mapped to the overflow uid
    [InlineData(65534u, "0 100000 65536\n", false)]                 // a rootless container: its root is mapped there
    [InlineData(65534u, null, false)]                                // no uid_map: unknown, refused
    [InlineData(65534u, "", false)]
    public void Root_owner_counts_as_the_overflow_uid_only_in_a_namespace_without_root(uint fileUid, string? uidMap, bool trusted) =>
        Assert.Equal(trusted, HookConfigFile.IsTrustedOwner(fileUid, 0, Kernel(uidMap)));

    [Fact]
    public void The_overflow_uid_comes_from_the_kernel()
    {
        Assert.True(HookConfigFile.IsTrustedOwner(65533, 0, Kernel("1002 1002 1\n", "65533\n")));
        Assert.False(HookConfigFile.IsTrustedOwner(65534, 0, Kernel("1002 1002 1\n", "65533\n")));
        Assert.True(HookConfigFile.IsTrustedOwner(65534, 0, Kernel("1002 1002 1\n", null)));
    }

    [Fact]
    public async Task A_config_file_of_root_is_read_inside_a_sandbox()
    {
        // The test's own uid plays the overflow uid: the file looks like root's file seen from a sandbox
        var me = UnixOwner.CurrentUid();
        var file = Path.Combine(_state, "hook.env");
        await File.WriteAllTextAsync(file, "SYSMON_LISTEN=tcp://127.0.0.1:9\n", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        var sandbox = Kernel($"{me + 1} 0 1\n", $"{me}\n");

        Assert.Equal("tcp://127.0.0.1:9", HookConfigFile.Load(file, me + 2, sandbox)("SYSMON_LISTEN"));
        Assert.Throws<HookException>(() => HookConfigFile.Load(file, me + 2, Kernel($"0 0 {me + 3}\n", $"{me}\n")));
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherWrite);
        Assert.Throws<HookException>(() => HookConfigFile.Load(file, me + 2, sandbox));
    }

    [Fact]
    public async Task Without_a_config_file_a_remote_address_is_refused()
    {
        var (_, output, err) = await Run(HookClientKind.Claude, HookEvent.PreToolUse, ClaudeDocker, Env("tcp://192.0.2.1:8765"));
        Assert.Equal("", output);
        Assert.Contains("must be a loopback address", err);
    }

    [Fact]
    public async Task Reasons_reach_the_agent_without_control_characters()
    {
        using var server = new FakeHookServer((_, _) => FakeHookServer.Ok("""{"status":"warn","reasons":["a\nb\u202ec"]}"""));
        var (_, output, _) = await Run(HookClientKind.Claude, HookEvent.PreToolUse, ClaudeLs, Env(server.Listen));
        Assert.Contains("is warn: abc.", output);
    }

    [Fact]
    public void Listener_of_a_loopback_port_is_found_and_judged()
    {
        const string head = "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n";
        static string Line(string local, string state, int uid) => $"   0: {local} 00000000:0000 {state} 00000000:00000000 00:00000000 00000000 {uid,5}        0 1 1\n";
        var at = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 8765); // 223D

        Assert.Equal(1001u, LoopbackPeer.ListenerUid(at, head + Line("00000000:223D", "0A", 5) + Line("0100007F:223D", "0A", 1001), null));
        Assert.Equal(5u, LoopbackPeer.ListenerUid(at, head + Line("00000000:223D", "0A", 5), null));
        Assert.Equal(7u, LoopbackPeer.ListenerUid(at, head, head + Line(new string('0', 32) + ":223D", "0A", 7)));
        Assert.Equal(8u, LoopbackPeer.ListenerUid(at, null, Line("0000000000000000FFFF00000100007F:223D", "0A", 8)));
        // another port, another address, a connection
        Assert.Null(LoopbackPeer.ListenerUid(at, head + Line("0100007F:223E", "0A", 9) + Line("0200007F:223D", "0A", 9) + Line("0100007F:223D", "01", 9), null));

        Assert.All(new uint[] { 0, 999, 61184, 65519, 65534, 1000 }, u => Assert.True(LoopbackPeer.IsTrusted(u, 1000)));
        Assert.False(LoopbackPeer.IsTrusted(1001, 1000));
    }

    [Fact]
    public async Task Parallel_sessions_each_get_the_context_once_and_the_kill_once()
    {
        var kill = KillAt(5);
        using var server = new FakeHookServer((tool, _) => tool == "earlyoom" ? EarlyOomReply(5)
            : FakeHookServer.Ok($$"""{"status":"warn","reasons":["r"],"last_kill_at":"{{kill}}"}"""));
        foreach (var session in new[] { "a", "b" })
        {
            var pre = $$$"""{"session_id":"{{{session}}}","hook_event_name":"PreToolUse","tool_name":"Bash","tool_input":{"command":"ls"}}""";
            var post = $$$"""{"session_id":"{{{session}}}","hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"ls"}}""";
            Assert.Contains("warn", (await Run(HookClientKind.Claude, HookEvent.PreToolUse, pre, Env(server.Listen))).Out);
            Assert.Equal("", (await Run(HookClientKind.Claude, HookEvent.PreToolUse, pre, Env(server.Listen))).Out);
            Assert.Contains("cc1plus", (await Run(HookClientKind.Claude, HookEvent.PostToolUse, post, Env(server.Listen))).Out);
        }
    }

    [Fact]
    public async Task A_subagent_gets_the_context_once_even_if_its_session_already_had_it()
    {
        using var server = new FakeHookServer((_, _) => FakeHookServer.Ok("""{"status":"warn","reasons":["r"]}"""));
        foreach (var agent in new[] { "", "\"agent_id\":\"a1\",", "\"agent_id\":\"a2\"," })
        {
            var pre = $$$"""{"session_id":"s",{{{agent}}}"hook_event_name":"PreToolUse","tool_name":"Bash","tool_input":{"command":"ls"}}""";
            Assert.Contains("warn", (await Run(HookClientKind.Claude, HookEvent.PreToolUse, pre, Env(server.Listen))).Out);
            Assert.Equal("", (await Run(HookClientKind.Claude, HookEvent.PreToolUse, pre, Env(server.Listen))).Out);
        }
    }

    // ---- end to end against the real server with forced thresholds ----

    [Fact]
    public async Task End_to_end_against_the_real_http_server_at_critical()
    {
        // The rig's default root has critical memory pressure; the token goes through the real check.
        await using var h = HttpHarness.Start(unix: false, rig: new TestRig(calmRoot: false), token: "e2e-token");
        var listen = "tcp://127.0.0.1:" + ((IPEndPoint)h.Server.LocalEndPoint!).Port;

        var deny = await Run(HookClientKind.Claude, HookEvent.PreToolUse, ClaudeDocker, Env(listen, "e2e-token", 2000));
        Assert.Equal("", deny.Err);
        using var d = JsonDocument.Parse(deny.Out);
        Assert.Equal("deny", d.RootElement.GetProperty("hookSpecificOutput").GetProperty("permissionDecision").GetString());

        var ctx = await Run(HookClientKind.Claude, HookEvent.PreToolUse, ClaudeLs, Env(listen, "e2e-token", 2000));
        using var c = JsonDocument.Parse(ctx.Out);
        Assert.Contains("critical", c.RootElement.GetProperty("hookSpecificOutput").GetProperty("additionalContext").GetString());

        var copilot = await Run(HookClientKind.Copilot, HookEvent.PreToolUse,
            """{"toolName":"bash","toolArgs":{"command":"docker build ."}}""", Env(listen, "e2e-token", 2000));
        using var p = JsonDocument.Parse(copilot.Out);
        Assert.Equal("deny", p.RootElement.GetProperty("permissionDecision").GetString());

        var wrongToken = await Run(HookClientKind.Claude, HookEvent.PreToolUse, ClaudeDocker, Env(listen, "wrong", 2000));
        Assert.Equal((0, ""), (wrongToken.Code, wrongToken.Out));
        Assert.Contains("401", wrongToken.Err);
    }

    [Fact]
    public async Task End_to_end_over_a_unix_socket_when_calm_is_silent()
    {
        await using var h = HttpHarness.Start(unix: true, rig: new TestRig(calmRoot: true));
        var r = await Run(HookClientKind.Claude, HookEvent.PreToolUse, ClaudeDocker, Env("unix://" + h.SocketPath, null, 2000));
        Assert.Equal((0, "", ""), (r.Code, r.Out, r.Err));
    }
}
