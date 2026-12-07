"""Run the installed Windows MPP writer from a trusted local Dinext worker."""

import json
import os
import re
import subprocess
from pathlib import Path, PureWindowsPath
from tempfile import TemporaryDirectory

import frappe
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import rsa

from dinext_msproject.exchange import ExchangeError

_INTERNAL_KEY = "DINEXT_MPP_INTERNAL_VERIFIER_PRIVATE_KEY_PATH"
_CONTRACTOR_KEY = "DINEXT_MPP_VERIFIER_PRIVATE_KEY_PATH"
_RUN_TIMEOUT = 120
_MAX_REPORT_BYTES = 64 * 1024


def require_probe() -> Path:
    configured_path = frappe.conf.get("ms_project_2019_probe")
    if not isinstance(configured_path, str) or not Path(configured_path).is_absolute():
        raise ExchangeError("export_verifier_unconfigured", 409)
    probe = Path(configured_path)
    if probe.name != "Dinext.Project.DesktopProbe.exe" or not probe.is_file():
        raise ExchangeError("export_verifier_unconfigured", 409)
    return probe


def render_native_mpp(manifest: str, *, contractor: bool, max_bytes: int) -> tuple[dict, bytes, str]:
    probe = require_probe()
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
                ["wslpath", "-w", staging], text=True, timeout=5).strip())
            env = os.environ.copy()
            env.pop(_INTERNAL_KEY, None)
            env.pop(_CONTRACTOR_KEY, None)
            env_var = _CONTRACTOR_KEY if contractor else _INTERNAL_KEY
            env[env_var] = str(windows_root / key_path.name)
            env["WSLENV"] = ":".join(filter(None, (env.get("WSLENV"), env_var)))
            interop = frappe.conf.get("ms_project_2019_interop_socket")
            if interop:
                env["WSL_INTEROP"] = interop
            mode = "export-contractor" if contractor else "export-schedule"
            subprocess.run([str(probe), mode, "2019", str(windows_root / "manifest.json"),
                            str(windows_root / "schedule.mpp"), str(windows_root / "report.json")],
                           env=env, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE,
                           timeout=_RUN_TIMEOUT, check=True)
            artifact, report = root / "schedule.mpp", root / "report.json"
            if artifact.stat().st_size > max_bytes or report.stat().st_size > _MAX_REPORT_BYTES:
                raise ExchangeError("export_verification_failed", 409)
            verified = json.loads(report.read_text(encoding="utf-8-sig"))
            if not contractor:
                env.pop(env_var, None)
                try:
                    identity = subprocess.run([str(probe), "working-content-sha256", str(windows_root / artifact.name)],
                                              env=env, capture_output=True, timeout=15, check=False)
                except subprocess.TimeoutExpired:
                    frappe.logger("dinext_msproject").warning("Project 2019 content identity timed out")
                else:
                    content_sha256 = identity.stdout.strip().decode("ascii", errors="replace")
                    if identity.returncode == 0 and re.fullmatch(r"[0-9a-f]{64}", content_sha256):
                        verified["workingContentSha256"] = content_sha256
                    elif identity.returncode != 2:
                        frappe.logger("dinext_msproject").warning("Project 2019 content identity could not be recorded")
            return verified, artifact.read_bytes(), public_key
        except subprocess.CalledProcessError as error:
            if b"Close Project before starting a probe." in (error.stderr or b""):
                raise ExchangeError("export_project_busy", 409) from error
            raise ExchangeError("export_verification_failed", 409) from error
        except (OSError, ValueError, subprocess.SubprocessError) as error:
            raise ExchangeError("export_verification_failed", 409) from error
