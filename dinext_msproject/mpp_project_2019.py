"""Run the installed Windows MPP reader and writer from Dinext."""

import base64
import json
import os
import re
import shutil
import subprocess
from pathlib import Path, PureWindowsPath
from tempfile import TemporaryDirectory
from time import monotonic

import frappe
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import rsa

from dinext_msproject.exchange import ExchangeError

_INTERNAL_KEY = "DINEXT_MPP_INTERNAL_VERIFIER_PRIVATE_KEY_PATH"
_CONTRACTOR_KEY = "DINEXT_MPP_VERIFIER_PRIVATE_KEY_PATH"
_WORKING_DIGEST_PATH = "DINEXT_MPP_WORKING_DIGEST_PATH"
_RETURN_REFERENCE = "DINEXT_MPP_RETURN_REFERENCE"
_RETURN_BASELINE_PATH = "DINEXT_MPP_RETURN_BASELINE_PATH"
_RUN_TIMEOUT = 120
_REQUEST_BUDGET = 105
_PROJECT_LOCK = "dinext-msproject-2019"
_MAX_REPORT_BYTES = 64 * 1024
_MAX_EXTRACTION_BYTES = 32 * 1024 * 1024
_WSL_LAUNCH_TIMEOUT = re.compile(rb"(?m)^<\d+>WSL .* ERROR: UtilAcceptVsock:\d+: accept4 failed 110\r?$")
_EXCLUSIVE_PROBE_BUSY = b"Close Project before starting a probe."
_WINDOWS_POWERSHELL = "/mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe"
_PHASE_TRACE = re.compile(rb"(?m)^dinext-mpp-(?:phase [a-z-]+ \d{1,8}|error [a-zA-Z]+ [0-9A-F]{8})\r?$")
_RPC_DISCONNECTED = re.compile(rb"(?m)^dinext-mpp-error (?:COMException|TargetInvocationException) (?:800706BA|80010108)\r?$")


def require_probe() -> Path:
    configured_path = frappe.conf.get("ms_project_2019_probe")
    if not isinstance(configured_path, str) or not Path(configured_path).is_absolute():
        raise ExchangeError("export_verifier_unconfigured", 409)
    probe = Path(configured_path)
    if probe.name != "Dinext.Project.DesktopProbe.exe" or not probe.is_file():
        raise ExchangeError("export_verifier_unconfigured", 409)
    return probe


def probe_build() -> list:
    probe = require_probe()
    # Framework-dependent deployments can update the DLL without replacing the app host.
    library = probe.with_suffix(".dll")
    build = []
    for path in (probe, library):
        try:
            stat = path.stat()
        except FileNotFoundError:
            continue
        build.append((str(path), stat.st_size, stat.st_mtime_ns))
    return build


def native_deadline() -> float:
    return monotonic() + _REQUEST_BUDGET


def _remaining(deadline: float, limit: float = _RUN_TIMEOUT) -> float:
    remaining = min(limit, deadline - monotonic())
    if remaining <= 0:
        raise ExchangeError("project_verification_timeout", 503)
    return remaining


def project_lock(deadline: float):
    return frappe.cache.lock(_PROJECT_LOCK, timeout=_RUN_TIMEOUT + 30, blocking_timeout=_remaining(deadline, 8))


def _probe_environment() -> dict[str, str]:
    env = os.environ.copy()
    env.pop(_INTERNAL_KEY, None)
    env.pop(_CONTRACTOR_KEY, None)
    env.pop(_WORKING_DIGEST_PATH, None)
    env.pop(_RETURN_REFERENCE, None)
    env.pop(_RETURN_BASELINE_PATH, None)
    interop = frappe.conf.get("ms_project_2019_interop_socket")
    if interop:
        env["WSL_INTEROP"] = interop
    return env


def _run_probe(command: list[str], env: dict[str, str], *outputs: Path,
               deadline: float | None = None) -> subprocess.CompletedProcess:
    started = monotonic()
    deadline = started + _RUN_TIMEOUT if deadline is None else deadline
    action = command[1] if len(command) > 1 else "probe"
    options = {"env": env, "stdout": subprocess.DEVNULL, "stderr": subprocess.PIPE}
    try:
        result = subprocess.run(command, timeout=_remaining(deadline), **options)
    except subprocess.TimeoutExpired as error:
        _log_probe(action, started, None, error.stderr)
        raise ExchangeError("project_verification_timeout", 503) from error
    trace = b""
    if _wsl_launch_timed_out(result, outputs):
        _log_probe(action, started, result.returncode, b"dinext-mpp-phase wsl-launch-timeout 0")
        executable = subprocess.check_output(["wslpath", "-w", command[0]], env=env, text=True,
                                             timeout=_remaining(deadline, 5)).strip()
        arguments = base64.b64encode(json.dumps([executable, *command[1:]]).encode()).decode("ascii")
        # Start the probe inside Windows after a WSL launch socket failed. The
        # encoded array preserves paths with spaces without invoking a shell on them.
        script = f"""
$values = ConvertFrom-Json ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{arguments}')))
$probe = $values[0]
$probeArgs = $values[1..($values.Length - 1)]
& $probe @probeArgs
if ($null -eq $LASTEXITCODE) {{ exit 1 }}
exit $LASTEXITCODE
"""
        encoded = base64.b64encode(script.encode("utf-16-le")).decode("ascii")
        powershell = shutil.which("powershell.exe", path=env.get("PATH")) or _WINDOWS_POWERSHELL
        try:
            result = subprocess.run([powershell, "-NoProfile", "-NonInteractive", "-EncodedCommand", encoded],
                                    timeout=_remaining(deadline), **options)
        except subprocess.TimeoutExpired as error:
            _log_probe(action, started, None, error.stderr)
            raise ExchangeError("project_verification_timeout", 503) from error
        if _wsl_launch_timed_out(result, outputs):
            _log_probe(action, started, result.returncode, b"dinext-mpp-phase wsl-fallback-timeout 0")
            raise ExchangeError("project_interop_disconnected", 503)
        trace = b"dinext-mpp-phase wsl-fallback-result 0\n"
    _log_probe(action, started, result.returncode, trace + result.stderr)
    return result


def _wsl_launch_timed_out(result: subprocess.CompletedProcess, outputs: tuple[Path, ...]) -> bool:
    return (result.returncode != 0 and _WSL_LAUNCH_TIMEOUT.search(result.stderr) is not None
            and not any(path.exists() for path in outputs))


def _log_probe(action: str, started: float, status: int | None, stderr: bytes | None) -> None:
    phases = ", ".join(line.strip().decode("ascii") for line in _PHASE_TRACE.findall(stderr or b"")[-20:])
    if phases or status is None:
        logger = frappe.logger("dinext_msproject_timing")
        logger.setLevel("INFO")
        logger.info("MPP %s exit=%s elapsed=%.2fs %s", action, status, monotonic() - started, phases)


def extract_native_mpp(source: bytes, *, deadline: float | None = None) -> dict:
    probe = require_probe()
    deadline = native_deadline() if deadline is None else deadline
    return _with_project_reconnect(lambda: _extract_native_mpp(probe, source, deadline), deadline)


def _extract_native_mpp(probe: Path, source: bytes, deadline: float) -> dict:
    with TemporaryDirectory(prefix="dinext-mpp-import-") as staging:
        root = Path(staging)
        (root / "source.mpp").write_bytes(source)
        try:
            windows_root = PureWindowsPath(subprocess.check_output(
                ["wslpath", "-w", staging], text=True, timeout=_remaining(deadline, 5)).strip())
            report = root / "report.json"
            result = _run_probe([str(probe), "extract", "2019", str(windows_root / "source.mpp"),
                                 str(windows_root / report.name)], _probe_environment(), report, deadline=deadline)
            if result.returncode == 4 or _EXCLUSIVE_PROBE_BUSY in result.stderr:
                raise ExchangeError("export_project_busy", 409)
            if result.returncode and _RPC_DISCONNECTED.search(result.stderr):
                raise ExchangeError("project_interop_disconnected", 503)
            if result.returncode not in (0, 3) or report.stat().st_size > _MAX_EXTRACTION_BYTES:
                raise ExchangeError("desktop_extraction_failed", 422)
            extracted = json.loads(report.read_text(encoding="utf-8-sig"))
            if not isinstance(extracted, dict):
                raise ExchangeError("desktop_extraction_failed", 422)
            if (extracted.get("status") == "desktop_extraction_failed"
                    and extracted.get("hResult") in ("0x800706BA", "0x80010108")):
                raise ExchangeError("project_interop_disconnected", 503)
            return extracted
        except ExchangeError:
            raise
        except (OSError, ValueError, subprocess.SubprocessError) as error:
            raise ExchangeError("desktop_extraction_failed", 422) from error


def render_native_mpp(manifest: str, *, contractor: bool, max_bytes: int,
                      deadline: float | None = None, return_reference: str | None = None) -> tuple[dict, bytes, str]:
    probe = require_probe()
    deadline = monotonic() + _RUN_TIMEOUT if deadline is None else deadline
    return _with_project_reconnect(
        lambda: _render_native_mpp(probe, manifest, contractor, max_bytes, deadline, return_reference), deadline)


def _with_project_reconnect(run, deadline: float):
    try:
        return run()
    except ExchangeError as error:
        if error.code != "project_interop_disconnected":
            raise
        _remaining(deadline)
    # A new probe owns a fresh staging directory and reacquires the Project window.
    # This reuses the request's deadline and never restarts the interactive Project process.
    return run()


def _render_native_mpp(probe: Path, manifest: str, contractor: bool, max_bytes: int,
                       deadline: float, return_reference: str | None = None) -> tuple[dict, bytes, str]:
    key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
    public_key = key.public_key().public_bytes(serialization.Encoding.PEM,
                                              serialization.PublicFormat.SubjectPublicKeyInfo).decode("ascii")
    with TemporaryDirectory(prefix="dinext-mpp-") as staging:
        root = Path(staging)
        (root / "manifest.json").write_text(manifest, encoding="utf-8")
        key_path = root / "one-use.pem"
        with os.fdopen(os.open(key_path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600), "wb") as output:
            output.write(key.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8,
                                           serialization.NoEncryption()))
        try:
            windows_root = PureWindowsPath(subprocess.check_output(
                ["wslpath", "-w", staging], text=True, timeout=_remaining(deadline, 5)).strip())
            env = _probe_environment()
            env_var = _CONTRACTOR_KEY if contractor else _INTERNAL_KEY
            env[env_var] = str(windows_root / key_path.name)
            bridge_vars = [env.get("WSLENV"), env_var]
            working_digest = root / "working-content.sha256"
            if not contractor:
                env[_WORKING_DIGEST_PATH] = str(windows_root / working_digest.name)
                bridge_vars.append(_WORKING_DIGEST_PATH)
            baseline = root / "return-baseline.json"
            if return_reference is not None:
                env[_RETURN_REFERENCE] = return_reference
                env[_RETURN_BASELINE_PATH] = str(windows_root / baseline.name)
                bridge_vars.extend((_RETURN_REFERENCE, _RETURN_BASELINE_PATH))
            env["WSLENV"] = ":".join(filter(None, bridge_vars))
            mode = "export-contractor" if contractor else "export-schedule"
            artifact, report = root / "schedule.mpp", root / "report.json"
            _run_probe([str(probe), mode, "2019", str(windows_root / "manifest.json"),
                        str(windows_root / artifact.name), str(windows_root / report.name)],
                       env, artifact, report, deadline=deadline).check_returncode()
            if artifact.stat().st_size > max_bytes or report.stat().st_size > _MAX_REPORT_BYTES:
                raise ExchangeError("export_verification_failed", 409)
            verified = json.loads(report.read_text(encoding="utf-8-sig"))
            if return_reference is not None:
                if baseline.stat().st_size > _MAX_EXTRACTION_BYTES:
                    raise ExchangeError("export_verification_failed", 409)
                verified["returnBaseline"] = json.loads(baseline.read_text(encoding="utf-8-sig"))
            if not contractor:
                env.pop(env_var, None)
                env.pop(_WORKING_DIGEST_PATH, None)
                env.pop(_RETURN_REFERENCE, None)
                env.pop(_RETURN_BASELINE_PATH, None)
                content_sha256 = _read_working_digest(working_digest, probe, windows_root / artifact.name, env, deadline)
                if content_sha256 is not None:
                    verified["workingContentSha256"] = content_sha256
            return verified, artifact.read_bytes(), public_key
        except subprocess.CalledProcessError as error:
            if error.returncode == 4 or _EXCLUSIVE_PROBE_BUSY in (error.stderr or b""):
                raise ExchangeError("export_project_busy", 409) from error
            if _RPC_DISCONNECTED.search(error.stderr or b""):
                raise ExchangeError("project_interop_disconnected", 503) from error
            raise ExchangeError("export_verification_failed", 409) from error
        except ExchangeError:
            raise
        except (OSError, ValueError, subprocess.SubprocessError) as error:
            raise ExchangeError("export_verification_failed", 409) from error


def _read_working_digest(report: Path, probe: Path, artifact: PureWindowsPath, env: dict[str, str],
                         deadline: float) -> str | None:
    try:
        with report.open("rb") as digest:
            value = digest.read(65)
    except FileNotFoundError:
        # A previously installed probe still supports the separate digest command.
        try:
            result = subprocess.run([str(probe), "working-content-sha256", str(artifact)], env=env,
                                    capture_output=True, timeout=_remaining(deadline, 15), check=False)
        except subprocess.TimeoutExpired:
            frappe.logger("dinext_msproject").warning("Project 2019 content identity timed out")
            return None
        if result.returncode == 2:
            return None
        value = result.stdout if result.returncode == 0 else b""
    except OSError:
        value = b""
    value = value.strip()
    if re.fullmatch(rb"[0-9a-f]{64}", value):
        return value.decode("ascii")
    frappe.logger("dinext_msproject").warning("Project 2019 content identity could not be recorded")
    return None
