"""Host process lifecycle, virtual environment, and backing store setup for OpenAPI fuzz runs."""
from __future__ import annotations

from .rules import *  # noqa: F401, F403
from .rules import _AGENT_BODY, _CURL_LINE, _ERROR_LINE, _FAILURE_LINE, _NOT_SET, _OPERATION_HEADER, _TEST_CASES  # noqa: F401
from .seeder import _render_body  # noqa: F401
from .seeder import *  # noqa: F401, F403



# --------------------------------------------------------------------------
# Processes
# --------------------------------------------------------------------------


def run_command(command: Sequence[str], *, env: Mapping[str, str] | None = None, cwd: pathlib.Path | None = None, check: bool = True, quiet: bool = False) -> subprocess.CompletedProcess[str]:
    """Runs a command and raises `FuzzError` with its output when `check` is set and it fails."""
    result = subprocess.run(  # noqa: S603 - the commands are built here, from constants and checked inputs
        list(command),
        env=dict(env) if env is not None else None,
        cwd=cwd,
        capture_output=True,
        text=True,
        check=False,
    )

    if check and result.returncode != 0:
        tail = (result.stdout + result.stderr).strip()[-1500:]
        raise FuzzError(f"'{' '.join(command[:3])}...' exited with {result.returncode}:\n{tail}")

    if not quiet and result.stdout.strip():
        print(result.stdout.rstrip())

    return result


def scrubbed_environment(extra: Mapping[str, str] | None = None) -> dict[str, str]:
    """The current environment without anything that would change what the host does."""
    environment = {key: value for key, value in os.environ.items() if not key.upper().startswith(SCRUBBED_PREFIXES)}
    environment.update(extra or {})

    return environment


def venv_executable(venv: pathlib.Path, name: str) -> pathlib.Path:
    folder, suffix = ("Scripts", ".exe") if os.name == "nt" else ("bin", "")

    return venv / folder / f"{name}{suffix}"


def ensure_venv(venv: pathlib.Path) -> pathlib.Path:
    """Creates the virtual environment from the hash-pinned requirements, once per requirements file."""
    if sys.version_info < (3, 11):
        raise FuzzError(f"Schemathesis {SCHEMATHESIS_VERSION} needs Python 3.11 or later; this is {sys.version.split()[0]}.")

    wanted = hashlib.sha256(REQUIREMENTS.read_bytes()).hexdigest()
    stamp = venv / ".requirements-sha256"
    schemathesis = venv_executable(venv, "schemathesis")

    if schemathesis.exists() and stamp.exists() and stamp.read_text(encoding="utf-8").strip() == wanted:
        return schemathesis

    print(f"Installing Schemathesis {SCHEMATHESIS_VERSION} into {venv} ...")
    shutil.rmtree(venv, ignore_errors=True)
    run_command([sys.executable, "-m", "venv", str(venv)], quiet=True)
    python = venv_executable(venv, "python")
    run_command([str(python), "-m", "pip", "install", "--disable-pip-version-check", "--no-input", "--quiet", "--require-hashes", "-r", str(REQUIREMENTS)], quiet=True)
    stamp.write_text(wanted, encoding="utf-8")

    return schemathesis


def build_host(with_ui: bool) -> None:
    command = ["dotnet", "build", str(SAMPLE_PROJECT), "-c", "Release", f"-m:{BUILD_PARALLELISM}", "--nologo", "-v:q"]

    if not with_ui:
        # The console is not part of the HTTP surface the document describes, and building it needs Node.
        command.append("-p:TraconFrontendEnabled=false")

    print("Building the reference host ...")
    run_command(command, env=scrubbed_environment({"MSBUILDDISABLENODEREUSE": "1"}), quiet=True)


def free_port() -> int:
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))

        return probe.getsockname()[1]


class Host:
    """The reference host as a child process."""

    def __init__(self, store_environment: Mapping[str, str], log_path: pathlib.Path, directory: pathlib.Path = SAMPLE_OUTPUT) -> None:
        self.directory = directory
        self.port = free_port()
        self.base_url = f"http://127.0.0.1:{self.port}"
        self.log_path = log_path
        self.environment = scrubbed_environment(
            {
                # Staging loads no user secrets, so a developer's real provider keys and shared
                # database never reach a run.
                "ASPNETCORE_ENVIRONMENT": "Staging",
                "Tracon__Demo__Roles__Enabled": "true",
                # The one route of the document the sample leaves unmapped by default: unmapped, its 404 would
                # not be the documented problem answer.
                "Tracon__Demo__MapMcpOAuthClientMetadata": "true",
                "Tracon__Ui__AuthToken": "",
                "Tracon__PostgreSql__ConnectionString": "",
                "Tracon__SqlServer__ConnectionString": "",
                "Tracon__Sqlite__ConnectionString": "",
                # Request logging at Information is most of a fuzz run's output and none of its findings: a crash is
                # logged at Error, which this keeps.
                "Logging__LogLevel__Default": "Warning",
                **store_environment,
            }
        )
        self.process: subprocess.Popen[bytes] | None = None

    def start(self) -> None:
        dll = self.directory / "Tracon.Api.dll"

        if not dll.exists():
            raise FuzzError(f"{dll} does not exist; run without --no-build first.")

        log = self.log_path.open("wb")
        self.process = subprocess.Popen(  # noqa: S603
            ["dotnet", str(dll), "--contentRoot", str(self.directory), "--urls", self.base_url],
            env=self.environment,
            stdout=log,
            stderr=subprocess.STDOUT,
            cwd=self.directory,
        )
        deadline = time.monotonic() + HOST_READY_SECONDS

        while time.monotonic() < deadline:
            if self.process.poll() is not None:
                raise FuzzError(f"The host exited with {self.process.returncode} before it was ready; see {self.log_path}.")

            if fetch_status(f"{self.base_url}/openapi/v1.json") == 200:
                return

            time.sleep(1)

        raise FuzzError(f"The host was not ready after {HOST_READY_SECONDS} s; see {self.log_path}.")

    def stop(self) -> None:
        process, self.process = self.process, None

        if process is None or process.poll() is not None:
            return

        process.terminate()

        try:
            process.wait(timeout=15)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait(timeout=15)


def fetch_status(url: str) -> int | None:
    try:
        with urllib.request.urlopen(url, timeout=5) as response:
            return response.status
    except urllib.error.HTTPError as error:
        return error.code
    except (urllib.error.URLError, OSError):
        return None


def fetch_json(url: str, headers: Mapping[str, str] | None = None) -> Any:
    request = urllib.request.Request(url, headers=dict(headers or {}))

    with urllib.request.urlopen(request, timeout=30) as response:
        return json.loads(response.read())


# --------------------------------------------------------------------------
# Stores
# --------------------------------------------------------------------------


def content_protection_key() -> dict[str, str]:
    """A throwaway key for the sample's content protection.

    The sample turns content protection on, and a SQL store then needs the raw key its configuration names; the
    in-memory store does not. Without it every agent run answers 502 and an attachment upload 500, so the leg would
    measure the missing key and not the store. The key lives in the host's environment for one run and nowhere else.
    """
    return {"Tracon__ContentProtection__RawKeys__sample": base64.b64encode(secrets.token_bytes(32)).decode("ascii")}


class Store:
    """The persistence of a run: nothing to start for `memory` and `sqlite`, a container otherwise."""

    def __init__(self, kind: str, output: pathlib.Path, external_connection_variable: str | None) -> None:
        self.kind = kind
        self.output = output
        self.external = external_connection_variable
        self.container: str | None = None
        self.image: str | None = None

    def start(self) -> dict[str, str]:
        """Starts what the store needs and returns the environment that points the host at it."""
        if self.kind == "memory":
            return {}

        if self.kind == "sqlite":
            database = self.output / "store.db"

            for suffix in ("", "-wal", "-shm"):
                pathlib.Path(str(database) + suffix).unlink(missing_ok=True)

            return {"Tracon__Sqlite__ConnectionString": f"Data Source={database}", **content_protection_key()}

        key = "Tracon__PostgreSql__ConnectionString" if self.kind == "postgres" else "Tracon__SqlServer__ConnectionString"

        if self.external:
            value = os.environ.get(self.external, "")

            if not value:
                raise FuzzError(f"--database-env names {self.external}, which is empty or unset.")

            return {key: value, **content_protection_key()}

        return {key: self._start_container(), **content_protection_key()}

    def _start_container(self) -> str:
        if shutil.which("docker") is None:
            raise FuzzError(f"The {self.kind} store needs Docker, or a connection string in an environment variable (--database-env).")

        self.container = CONTAINER_PREFIX + uuid.uuid4().hex[:8]
        port = free_port()
        password = "Fz" + secrets.token_hex(8) + "!9"

        if self.kind == "postgres":
            self.image = POSTGRES_IMAGE
            inner, environment = 5432, {"POSTGRES_PASSWORD": password, "POSTGRES_USER": "tracon", "POSTGRES_DB": "tracon"}
        else:
            self.image = SQLSERVER_IMAGE
            inner, environment = 1433, {"ACCEPT_EULA": "Y", "MSSQL_SA_PASSWORD": password}

        # The values reach the container through the client's own environment, so the password is
        # not on a command line that `ps` can show.
        command = ["docker", "run", "-d", "--rm", "--name", self.container, "-p", f"127.0.0.1:{port}:{inner}"]

        for name in environment:
            command += ["-e", name]

        run_command([*command, self.image], env=scrubbed_environment(environment), quiet=True)
        self._wait_ready(password)

        if self.kind == "postgres":
            return f"Host=127.0.0.1;Port={port};Database=tracon;Username=tracon;Password={password}"  # SYNTHETIC-CREDENTIAL: a throwaway password for a container that lives for one run

        return f"Server=127.0.0.1,{port};Database=master;User Id=sa;Password={password};TrustServerCertificate=true"  # SYNTHETIC-CREDENTIAL: a throwaway password for a container that lives for one run

    def _wait_ready(self, password: str) -> None:
        """Waits for a real query, three times in a row.

        The PostgreSQL image starts a temporary server that listens on a socket only, runs its
        init scripts and shuts it down; a readiness probe that passes in that window is followed by
        "the database system is shutting down". SQL Server accepts the login a few seconds before
        it takes queries.
        """
        assert self.container is not None
        deadline = time.monotonic() + DATABASE_READY_SECONDS
        consecutive = 0

        while time.monotonic() < deadline:
            if self.kind == "postgres":
                probe = ["docker", "exec", self.container, "psql", "-h", "127.0.0.1", "-U", "tracon", "-d", "tracon", "-tAc", "SELECT 1"]
                result = run_command(probe, check=False, quiet=True)
            else:
                result = None

                for tool in ("/opt/mssql-tools18/bin/sqlcmd", "/opt/mssql-tools/bin/sqlcmd"):
                    probe = ["docker", "exec", "-e", "SQLCMDPASSWORD", self.container, tool, "-C", "-S", "localhost", "-U", "sa", "-h", "-1", "-Q", "SET NOCOUNT ON; SELECT 1"]
                    result = run_command(probe, env=scrubbed_environment({"SQLCMDPASSWORD": password}), check=False, quiet=True)

                    if result.returncode == 0:
                        break

            if result is not None and result.returncode == 0 and result.stdout.strip().startswith("1"):
                consecutive += 1

                if consecutive >= 3:
                    return
            else:
                consecutive = 0

            time.sleep(1)

        raise FuzzError(f"The {self.kind} container was not ready after {DATABASE_READY_SECONDS} s.")

    def stop(self) -> None:
        container, self.container = self.container, None

        if container:
            run_command(["docker", "rm", "-f", container], check=False, quiet=True)
