
import sys
import os
import re
import json
import uuid
import base64
import shutil
import socket
import ipaddress
import ctypes
import subprocess
import shlex
import difflib
import importlib.util
import platform
import tempfile
import zipfile
import hashlib
import urllib.request
import urllib.error
from pathlib import Path
from datetime import datetime


# ============================================================
# Automatic dependency bootstrap
# ============================================================

def ensure_runtime_requirements():
    """
    Install missing third-party packages on first launch.
    Uses the same Python interpreter that launched this application.
    """
    required = {
        "paramiko": "paramiko>=3.4,<5",
        "PySide6": "PySide6>=6.7,<7",
    }

    missing = [
        package_spec
        for module_name, package_spec in required.items()
        if importlib.util.find_spec(module_name) is None
    ]

    if not missing:
        return

    print("\n[OfficeBridge] Missing Python packages detected:")
    for package in missing:
        print(f"  - {package}")
    print("[OfficeBridge] Installing requirements. Internet access is required on first launch...")

    # Ensure pip exists for this Python installation.
    pip_check = subprocess.run(
        [sys.executable, "-m", "pip", "--version"],
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace"
    )

    if pip_check.returncode != 0:
        print("[OfficeBridge] pip is missing; bootstrapping with ensurepip...")
        ensurepip = subprocess.run(
            [sys.executable, "-m", "ensurepip", "--upgrade"],
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            text=True,
            encoding="utf-8",
            errors="replace"
        )
        print(ensurepip.stdout)
        if ensurepip.returncode != 0:
            raise RuntimeError(
                "نصب pip ناموفق بود. Python را با گزینه pip نصب یا Repair کن."
            )

    command = [
        sys.executable, "-m", "pip", "install",
        "--disable-pip-version-check",
        "--upgrade",
    ]

    # --user is appropriate for a normal system Python, but pip rejects it
    # inside virtual environments.
    if sys.prefix == getattr(sys, "base_prefix", sys.prefix):
        command.append("--user")

    command.extend(missing)

    install = subprocess.run(
        command,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace"
    )
    print(install.stdout)

    if install.returncode != 0:
        raise RuntimeError(
            "دانلود یا نصب وابستگی‌های برنامه ناموفق بود. "
            "اتصال اینترنت، دسترسی به PyPI و نصب بودن Python/pip را بررسی کن."
        )

    # Make newly installed user-site packages visible in this process.
    import site
    try:
        site.addsitedir(site.getusersitepackages())
    except Exception:
        pass

    still_missing = [
        module_name
        for module_name in required
        if importlib.util.find_spec(module_name) is None
    ]
    if still_missing:
        raise RuntimeError(
            "نصب انجام شد اما این ماژول‌ها هنوز قابل شناسایی نیستند: "
            + ", ".join(still_missing)
            + ". برنامه را یک‌بار ببند و دوباره اجرا کن."
        )


ensure_runtime_requirements()

import paramiko

from PySide6.QtCore import QThread, Signal, Qt
from PySide6.QtWidgets import (
    QApplication, QMainWindow, QWidget, QVBoxLayout, QHBoxLayout,
    QFormLayout, QGroupBox, QLineEdit, QPushButton, QTextEdit,
    QFileDialog, QMessageBox, QLabel, QComboBox, QSpinBox, QScrollArea,
    QTreeWidget, QTreeWidgetItem, QToolButton, QListWidget, QInputDialog,
    QTabWidget, QCheckBox
)


# ============================================================
# Constants
# ============================================================

APP_NAME = "OfficeBridge Manager"
APP_VERSION = "1.3.0"
TASK_NAME = "OfficeBridge"

REMOTE_DIR = "/etc/xray-office"
REMOTE_CONFIG = f"{REMOTE_DIR}/portal.json"
REMOTE_UNIT = "/etc/systemd/system/xray-office-portal.service"

REMOTE_XRAY = "/usr/local/x-ui/bin/xray-linux-amd64"

WINDOWS_DIR = Path(os.environ.get(
    "ProgramData", r"C:\ProgramData"
)) / "OfficeBridge"

WINDOWS_XRAY = WINDOWS_DIR / "xray.exe"
WINDOWS_CONFIG = WINDOWS_DIR / "office-bridge.json"
WINDOWS_ERROR_LOG = WINDOWS_DIR / "error.log"
PROFILE_DIR = Path(os.environ.get("APPDATA", str(Path.home()))) / "OfficeBridge"
PROFILE_FILE = PROFILE_DIR / "profiles.json"
SSH_KNOWN_HOSTS = PROFILE_DIR / "known_hosts"



# ============================================================
# Configuration generators
# ============================================================

def _effective_profiles(values):
    """Return normalized enabled service profiles, preserving the legacy CRM setup."""
    profiles = values.get("profiles") or []
    normalized = []
    for index, item in enumerate(profiles):
        if not item.get("enabled", True):
            continue
        name = str(item.get("name") or f"Service {index + 1}").strip()
        host = str(item.get("target_host") or "").strip()
        port = int(item.get("target_port") or 0)
        local_port = int(item.get("local_port") or 0)
        profile_id = re.sub(r"[^a-zA-Z0-9_-]+", "-", str(item.get("id") or name)).strip("-").lower()
        if not profile_id:
            profile_id = f"service-{index + 1}"
        profile_id = profile_id[:32]
        if not host or not (1 <= port <= 65535) or not (1 <= local_port <= 65535):
            raise RuntimeError(f"پروفایل «{name}» آدرس یا پورت معتبر ندارد.")
        try:
            profile_uuid = str(uuid.UUID(str(item.get("uuid") or "")))
        except ValueError:
            raise RuntimeError(f"UUID پروفایل «{name}» معتبر نیست؛ آن را در فرم پروفایل اصلاح کن.")
        normalized.append({
            "id": profile_id,
            "name": name,
            "domain": str(item.get("domain") or "").strip(),
            "target_host": host,
            "target_port": port,
            "local_port": local_port,
            "uuid": profile_uuid,
            "enabled": True,
        })

    if profiles and not normalized:
        raise RuntimeError("همه پروفایل‌ها غیرفعال هستند؛ دست‌کم یک پروفایل را فعال کن.")

    if normalized:
        seen_ports = set()
        seen_ids = set()
        seen_uuids = set()
        for profile in normalized:
            if profile["local_port"] in seen_ports:
                raise RuntimeError(f"پورت محلی Portal تکراری است: {profile['local_port']}")
            if profile["id"] in seen_ids:
                raise RuntimeError(f"شناسه داخلی پروفایل تکراری است: {profile['id']}")
            if profile["uuid"] in seen_uuids:
                raise RuntimeError(f"UUID پروفایل تکراری است: {profile['name']}")
            seen_ports.add(profile["local_port"])
            seen_ids.add(profile["id"])
            seen_uuids.add(profile["uuid"])
        return normalized

    raise RuntimeError("هنوز پروفایل مقصدی تعریف نشده است؛ ابتدا در بخش پروفایل‌ها یک سرویس داخلی اضافه کن.")


def make_portal_config(values):
    profiles = _effective_profiles(values)
    clients = []
    tunnel_inbounds = []
    routing_rules = []

    for profile in profiles:
        clients.append({
            "id": profile["uuid"],
            "email": f"officebridge-{profile['id']}",
            "reverse": {"tag": f"office-reverse-out-{profile['id']}"}
        })
        entry_tag = f"office-entry-{profile['id']}"
        tunnel_inbounds.append({
            "tag": entry_tag,
            "listen": "127.0.0.1",
            "port": profile["local_port"],
            "protocol": "tunnel"
        })
        routing_rules.append({
            "type": "field",
            "inboundTag": [entry_tag],
            "outboundTag": f"office-reverse-out-{profile['id']}"
        })

    inbounds = [{
        "tag": "office-bridge",
        "listen": "0.0.0.0",
        "port": values["public_port"],
        "protocol": "vless",
        "settings": {"clients": clients, "decryption": "none"},
        "streamSettings": {
            "network": "raw",
            "security": "tls",
            "tlsSettings": {
                "certificates": [{
                    "certificateFile": values["cert_path"],
                    "keyFile": values["cert_key_path"]
                }]
            }
        }
    }] + tunnel_inbounds

    data = {
        "log": {"loglevel": "warning"},
        "inbounds": inbounds,
        "routing": {"rules": routing_rules},
        "outbounds": [{"tag": "direct", "protocol": "freedom"}]
    }
    return json.dumps(data, indent=2, ensure_ascii=False)


def make_bridge_config(values):
    profiles = _effective_profiles(values)
    routing_rules = []
    outbounds = [{"tag": "direct", "protocol": "freedom"}]

    for profile in profiles:
        profile_id = profile["id"]
        reverse_in_tag = f"office-reverse-in-{profile_id}"
        destination_tag = f"office-destination-{profile_id}"
        reverse_out_tag = f"office-reverse-out-{profile_id}"

        routing_rules.append({
            "type": "field",
            "inboundTag": [reverse_in_tag],
            "outboundTag": destination_tag
        })

        try:
            target_ip = ipaddress.ip_address(profile["target_host"])
            if target_ip.version != 4:
                raise RuntimeError("در این نسخه مقصدهای IPv6 برای پروفایل‌ها پشتیبانی نمی‌شوند.")
            resolved_ips = [str(target_ip)]
        except ValueError:
            try:
                resolved_ips = sorted({item[4][0] for item in socket.getaddrinfo(profile["target_host"], profile["target_port"], socket.AF_INET, socket.SOCK_STREAM)})
            except OSError as error:
                raise RuntimeError(f"نام مقصد پروفایل «{profile['name']}» به IPv4 تبدیل نشد: {error}")
            if not resolved_ips:
                raise RuntimeError(f"برای مقصد پروفایل «{profile['name']}» رکورد IPv4 پیدا نشد.")

        outbounds.append({
            "tag": destination_tag,
            "protocol": "freedom",
            "settings": {
                "redirect": f"{profile['target_host']}:{profile['target_port']}",
                "firewall": [{
                    "action": "allow",
                    "network": "tcp",
                    "ip": resolved_ip,
                    "port": str(profile["target_port"])
                } for resolved_ip in resolved_ips],
                "finalRules": [{
                    "action": "allow",
                    "network": "tcp",
                    "ip": [f"{resolved_ip}/32" for resolved_ip in resolved_ips],
                    "port": str(profile["target_port"])
                }]
            }
        })

        outbounds.append({
            "tag": reverse_out_tag,
            "protocol": "vless",
            "settings": {
                "address": values["host"],
                "port": values["public_port"],
                "id": profile["uuid"],
                "encryption": "none",
                "reverse": {"tag": reverse_in_tag}
            },
            "streamSettings": {
                "network": "raw",
                "security": "tls",
                "tlsSettings": {
                    "serverName": values.get("tls_server_name") or values["host"],
                    "allowInsecure": False
                }
            }
        })

    data = {
        "log": {"loglevel": "warning", "error": str(WINDOWS_ERROR_LOG)},
        "routing": {"rules": routing_rules},
        "outbounds": outbounds
    }
    return json.dumps(data, indent=2, ensure_ascii=True)


# ============================================================
# Windows helpers
# ============================================================

def is_windows_admin():
    try:
        return bool(ctypes.windll.shell32.IsUserAnAdmin())
    except Exception:
        return False


def run_powershell(script):
    encoded = base64.b64encode(
        script.encode("utf-16le")
    ).decode("ascii")

    result = subprocess.run(
        [
            "powershell.exe",
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass",
            "-EncodedCommand",
            encoded
        ],
        capture_output=True,
        text=True,
        timeout=60
    )

    if result.stdout.strip():
        return result.stdout.strip()

    if result.stderr.strip():
        return result.stderr.strip()

    return ""


def get_xray_version(executable):
    result = subprocess.run(
        [str(executable), "version"],
        capture_output=True,
        text=True,
        timeout=20
    )

    output = result.stdout + result.stderr

    if result.returncode != 0:
        raise RuntimeError(
            f"Cannot execute Xray version command:\n{output}"
        )

    match = re.search(r"Xray\s+([0-9.]+)", output)

    if not match:
        raise RuntimeError("Cannot identify Xray version.")

    return match.group(1)


# ============================================================
# SSH and deployment worker
# ============================================================

class DeploymentWorker(QThread):

    log = Signal(str)
    success = Signal(str)
    failure = Signal(str)
    data_ready = Signal(object)
    host_key_request = Signal(str)

    def __init__(self, values, mode="deploy", remote_path=None, remote_content=None):
        super().__init__()

        self.values = values
        self.mode = mode
        self.remote_path = remote_path
        self.remote_content = remote_content
        self.ssh = None
        self.remote_xray_path = str(values.get("remote_xray_path") or REMOTE_XRAY)
        self.remote_xray_version = str(values.get("remote_xray_version") or "")
        self.host_key_event = __import__("threading").Event()
        self.host_key_approved = False

        self.old_service_active = False
        self.had_old_config = False
        self.had_old_unit = False

        self.backup_stamp = datetime.now().strftime(
            "%Y%m%d-%H%M%S"
        )

    def say(self, message):
        self.log.emit(message)

    def run(self):
        try:
            if self.mode == "windows_discover":
                self.inspect_local_windows()
                self.success.emit("بررسی ویندوز کامل شد.")
                return
            if self.mode == "windows_install_xray":
                self.install_local_xray()
                self.success.emit("Xray ویندوز بررسی شد؛ نسخه سازگار آماده استفاده است.")
                return

            self.connect_ssh()

            if self.mode == "vps_install_prerequisites":
                self.install_vps_prerequisites()
                self.success.emit("پیش‌نیازهای VPS بررسی و نصب شدند.")
                return

            if self.mode == "ssh":
                self.remote(
                    "hostname && id && " + shlex.quote(self.remote_xray_path) + " version"
                )
                self.success.emit("SSH connection successful.")
                return

            if self.mode == "inspect_remote":
                self.inspect_remote_project()
                self.success.emit("اطلاعات OfficeBridge از VPS خوانده شد.")
                return

            if self.mode == "setup_discover":
                self.inspect_vps_for_setup()
                self.success.emit("بررسی اولیه VPS کامل شد؛ پیشنهادها آماده بازبینی هستند.")
                return
            if self.mode == "firewall_apply":
                self.apply_safe_ufw_rules()
                self.success.emit("قوانین UFW در صورت نیاز افزوده و بررسی شدند.")
                return

            if self.mode == "inspect_caddy":
                self.inspect_caddyfile()
                self.success.emit("Caddyfile از VPS خوانده شد.")
                return

            if self.mode == "save_caddy":
                self.save_caddyfile()
                self.success.emit("Caddyfile اعتبارسنجی و با موفقیت Reload شد.")
                return

            if self.mode == "save_remote_file":
                self.save_remote_project_file()
                self.success.emit("فایل انتخاب‌شده با موفقیت ذخیره شد.")
                return

            if self.mode == "delete_remote_file":
                self.delete_remote_project_file()
                self.success.emit("فایل انتخاب‌شده حذف شد.")
                return

            if self.mode == "remove_remote_project":
                self.remove_remote_project()
                self.success.emit("فایل‌های اختصاصی OfficeBridge از VPS حذف شدند.")
                return

            if self.mode == "inspect_remote_service":
                self.inspect_remote_service()
                self.success.emit("وضعیت و گزارش سرویس دریافت شد.")
                return

            if self.mode == "restore_remote_snapshot":
                self.restore_remote_snapshot()
                self.success.emit("Snapshot انتخاب‌شده بازیابی شد.")
                return

            self.deploy()

            self.success.emit(
                "OfficeBridge deployment completed successfully."
            )

        except Exception as error:
            self.failure.emit(str(error))

        finally:
            if self.ssh:
                self.ssh.close()

    # --------------------------------------------------------
    # SSH
    # --------------------------------------------------------

    def approve_host_key(self, approved):
        self.host_key_approved = bool(approved)
        self.host_key_event.set()

    def connect_ssh(self):
        self.say(
            f"Connecting to {self.values['host']} using SSH..."
        )

        client = paramiko.SSHClient()

        # Trust on first use is explicit: show the SHA-256 fingerprint and
        # persist only after the user approves it in the GUI.
        client.load_system_host_keys()
        if SSH_KNOWN_HOSTS.is_file():
            client.load_host_keys(str(SSH_KNOWN_HOSTS))

        worker = self
        class ConfirmHostKeyPolicy(paramiko.MissingHostKeyPolicy):
            def missing_host_key(self, ssh_client, hostname, key):
                fingerprint = "SHA256:" + base64.b64encode(
                    hashlib.sha256(key.asbytes()).digest()
                ).decode("ascii").rstrip("=")
                worker.host_key_event.clear()
                worker.host_key_approved = False
                worker.host_key_request.emit(
                    f"سرور SSH برای اولین بار دیده شده است.\n\nمیزبان: {hostname}\nنوع کلید: {key.get_name()}\nاثر انگشت SHA-256:\n{fingerprint}\n\nفقط در صورت تطبیق اثر انگشت با ارائه‌دهنده VPS، اعتماد کن."
                )
                if not worker.host_key_event.wait(120):
                    raise paramiko.SSHException("تأیید کلید میزبان در زمان مقرر انجام نشد.")
                if not worker.host_key_approved:
                    raise paramiko.SSHException("کاربر به کلید میزبان SSH اعتماد نکرد.")
                ssh_client.get_host_keys().add(hostname, key.get_name(), key)
                SSH_KNOWN_HOSTS.parent.mkdir(parents=True, exist_ok=True)
                ssh_client.save_host_keys(str(SSH_KNOWN_HOSTS))
                worker.say(f"کلید میزبان {hostname} پس از تأیید کاربر ذخیره شد.")

        client.set_missing_host_key_policy(ConfirmHostKeyPolicy())

        options = {
            "hostname": self.values["host"],
            "port": self.values["ssh_port"],
            "username": self.values["username"],
            "timeout": 15,
            "banner_timeout": 15,
            "auth_timeout": 20,
            "look_for_keys": True,
            "allow_agent": True
        }

        if self.values["auth_mode"] == "password":
            options["password"] = self.values["password"]
            options["look_for_keys"] = False
            options["allow_agent"] = False

        elif self.values["ssh_key"]:
            options["key_filename"] = self.values["ssh_key"]

        client.connect(**options)

        self.ssh = client
        self.say("SSH connection established.")

    def remote(self, command, check=True):
        stdin, stdout, stderr = self.ssh.exec_command(
            command,
            get_pty=False,
            timeout=900
        )

        output = stdout.read().decode(
            "utf-8", errors="replace"
        )

        error = stderr.read().decode(
            "utf-8", errors="replace"
        )

        code = stdout.channel.recv_exit_status()

        if output.strip():
            self.say(output.strip())

        if error.strip():
            self.say(error.strip())

        if check and code != 0:
            raise RuntimeError(
                f"Remote command failed ({code}):\n"
                f"{command}\n{error}\n{output}"
            )

        return code, output, error

    def upload(self, remote_path, content, mode="600"):
        sftp = self.ssh.open_sftp()

        try:
            with sftp.file(remote_path, "w") as file:
                file.write(content)

            sftp.chmod(remote_path, int(mode, 8))

        finally:
            sftp.close()

    def upload_bytes(self, remote_path, content, mode="600"):
        sftp = self.ssh.open_sftp()
        try:
            with sftp.file(remote_path, "wb") as file:
                file.write(content)
            sftp.chmod(remote_path, int(mode, 8))
        finally:
            sftp.close()

    # --------------------------------------------------------
    # Read / edit / remove only OfficeBridge-owned VPS files
    # --------------------------------------------------------

    def _allowed_remote_path(self, path):
        allowed = {REMOTE_CONFIG, REMOTE_UNIT}
        if path not in allowed:
            raise RuntimeError("مسیر فایل خارج از محدوده مدیریت OfficeBridge است.")
        return path

    def _read_remote_file(self, path):
        self._allowed_remote_path(path)
        sftp = self.ssh.open_sftp()
        try:
            with sftp.file(path, "r") as file:
                return file.read().decode("utf-8", errors="replace")
        except IOError:
            return None
        finally:
            sftp.close()

    def inspect_remote_project(self):
        self.say("در حال خواندن وضعیت سرویس و فایل‌های اختصاصی OfficeBridge...")
        _, hostname, _ = self.remote("hostname")
        _, active, _ = self.remote(
            "systemctl is-active xray-office-portal 2>/dev/null || true",
            check=False
        )
        _, enabled, _ = self.remote(
            "systemctl is-enabled xray-office-portal 2>/dev/null || true",
            check=False
        )

        files = {}
        for path in (REMOTE_CONFIG, REMOTE_UNIT):
            content = self._read_remote_file(path)
            files[path] = content
            if content is None:
                self.say(f"یافت نشد: {path}")
            else:
                self.say(f"موجود است: {path} ({len(content.encode('utf-8'))} bytes)")

        _, backup_output, _ = self.remote(
            "if [ -d /root/officebridge-backups ]; then "
            "for d in /root/officebridge-backups/[0-9]*; do "
            "[ -d \"$d\" ] || continue; "
            "[ -f \"$d/portal.json\" ] || [ -f \"$d/xray-office-portal.service\" ] || continue; "
            "basename \"$d\"; done | grep -E '^[0-9]{8}-[0-9]{6}$' | sort -r; fi",
            check=False
        )
        payload = {
            "hostname": hostname.strip(),
            "service_active": active.strip() or "unknown",
            "service_enabled": enabled.strip() or "unknown",
            "files": files,
            "backups": [item.strip() for item in backup_output.splitlines() if item.strip()],
        }
        self.data_ready.emit(payload)

    def _github_latest_xray_asset(self, platform_key, target_version=""):
        headers = {
            "User-Agent": "OfficeBridge-Manager/1.3.0",
            "Accept": "application/vnd.github+json"
        }
        if target_version:
            tag = target_version if target_version.startswith("v") else "v" + target_version
            api = "https://api.github.com/repos/XTLS/Xray-core/releases/tags/" + tag
            request = urllib.request.Request(api, headers=headers)
            try:
                with urllib.request.urlopen(request, timeout=30) as response:
                    release = json.loads(response.read().decode("utf-8"))
            except urllib.error.HTTPError as error:
                if error.code != 404 or tag == target_version:
                    raise
                api = "https://api.github.com/repos/XTLS/Xray-core/releases/tags/" + target_version
                request = urllib.request.Request(api, headers=headers)
                with urllib.request.urlopen(request, timeout=30) as response:
                    release = json.loads(response.read().decode("utf-8"))
        else:
            api = "https://api.github.com/repos/XTLS/Xray-core/releases/latest"
            request = urllib.request.Request(api, headers=headers)
            with urllib.request.urlopen(request, timeout=30) as response:
                release = json.loads(response.read().decode("utf-8"))
        assets = release.get("assets") or []
        candidates = [a for a in assets if str(a.get("name", "")).lower() == platform_key.lower()]
        if not candidates:
            raise RuntimeError(f"در آخرین انتشار رسمی Xray فایل سازگار پیدا نشد: {platform_key}")
        return release, candidates[0]

    def inspect_local_windows(self):
        if os.name != "nt":
            raise RuntimeError("این عملیات باید روی ویندوز اجرا شود.")
        version = platform.version()
        machine = platform.machine()
        arch = platform.architecture()[0]
        admin = is_windows_admin()
        xray_candidate = str(self.values.get("xray_path") or "").strip()
        if not xray_candidate:
            existing = WINDOWS_XRAY if WINDOWS_XRAY.is_file() else None
            if existing is None:
                found = shutil.which("xray.exe") or shutil.which("xray")
                existing = Path(found) if found else None
            xray_candidate = str(existing) if existing else ""
        xray_version = "نصب نیست"
        if xray_candidate and Path(xray_candidate).is_file():
            try:
                xray_version = get_xray_version(Path(xray_candidate))
            except Exception as error:
                xray_version = "نامعتبر: " + str(error)
        info = {
            "os": platform.platform(),
            "windows_version": version,
            "machine": machine,
            "architecture": arch,
            "is_admin": admin,
            "programdata_writable": os.access(os.environ.get("ProgramData", str(Path.home())), os.W_OK),
            "xray_path": xray_candidate,
            "xray_version": xray_version,
            "python_runtime": sys.version.split()[0],
        }
        self.say("بررسی محلی ویندوز انجام شد؛ هنوز تغییری اعمال نشده است.")
        self.data_ready.emit({"windows_discovery": info})

    @staticmethod
    def _safe_extract_zip(archive_path, destination):
        root = Path(destination).resolve()
        with zipfile.ZipFile(archive_path) as archive:
            for item in archive.infolist():
                target = (root / item.filename).resolve()
                if target != root and root not in target.parents:
                    raise RuntimeError("مسیر نامعتبر داخل ZIP شناسایی شد؛ استخراج متوقف شد.")
                if item.file_size > 512 * 1024 * 1024:
                    raise RuntimeError("فایل داخل بسته از حد مجاز 512MB بزرگ‌تر است.")
            archive.extractall(root)

    @staticmethod
    def _assert_binary_architecture(binary_path, target_arch, windows=False):
        data = Path(binary_path).read_bytes()[:4096]
        if windows:
            if len(data) < 64 or data[:2] != b"MZ":
                raise RuntimeError("فایل اجرایی بسته، PE معتبر ویندوز نیست.")
            pe_offset = int.from_bytes(data[0x3C:0x40], "little")
            with open(binary_path, "rb") as stream:
                stream.seek(pe_offset)
                header = stream.read(6)
            if len(header) < 6 or header[:4] != b"PE\0\0":
                raise RuntimeError("ساختار PE فایل Xray معتبر نیست.")
            machine = int.from_bytes(header[4:6], "little")
            expected = {"amd64": 0x8664, "x86_64": 0x8664, "arm64": 0xAA64, "aarch64": 0xAA64, "x86": 0x14C, "i386": 0x14C, "i686": 0x14C}
        else:
            if len(data) < 20 or data[:4] != b"\x7fELF":
                raise RuntimeError("فایل اجرایی بسته، ELF معتبر لینوکس نیست.")
            endian = "little" if data[5] == 1 else "big" if data[5] == 2 else None
            if endian is None:
                raise RuntimeError("فرمت endian فایل ELF نامعتبر است.")
            machine = int.from_bytes(data[18:20], endian)
            expected = {"x86_64": 62, "amd64": 62, "aarch64": 183, "arm64": 183, "armv7l": 40, "i386": 3, "i686": 3}
        wanted = expected.get(str(target_arch).lower())
        if wanted is None or machine != wanted:
            raise RuntimeError(f"معماری فایل Xray با سیستم مقصد سازگار نیست. سیستم: {target_arch}، شناسه باینری: {machine}.")

    def _read_offline_archive(self):
        package = str(self.values.get("offline_xray_package") or "").strip()
        if not package:
            return None
        path = Path(package)
        expected = re.sub(r"\s+", "", str(self.values.get("offline_xray_sha256") or "")).lower()
        if not path.is_file() or path.suffix.lower() != ".zip":
            raise RuntimeError("بسته آفلاین Xray باید یک فایل ZIP موجود باشد.")
        if not re.fullmatch(r"[0-9a-f]{64}", expected):
            raise RuntimeError("برای نصب آفلاین، SHA-256 مورد اعتماد ۶۴ کاراکتری را وارد کن.")
        digest = hashlib.sha256(path.read_bytes()).hexdigest()
        if digest != expected:
            raise RuntimeError(f"SHA-256 بسته آفلاین مطابقت ندارد. مقدار واقعی: {digest}")
        self.say("SHA-256 بسته آفلاین تأیید شد: " + digest)
        return path

    def install_local_xray(self):
        if os.name != "nt":
            raise RuntimeError("نصب Xray ویندوز فقط روی ویندوز قابل اجراست.")
        target_version = str(self.values.get("remote_xray_version") or "").strip()
        selected = str(self.values.get("xray_path") or "").strip()
        existing_candidates = [Path(selected)] if selected else []
        existing_candidates.append(WINDOWS_XRAY)
        for candidate in existing_candidates:
            if candidate.is_file():
                try:
                    current_version = get_xray_version(candidate)
                except Exception:
                    continue
                if not target_version or current_version == target_version:
                    self.say(f"Xray موجود و سازگار است؛ دانلود مجدد انجام نشد: {candidate} ({current_version})")
                    self.values["xray_path"] = str(candidate)
                    self.data_ready.emit({"windows_xray_installed": {"path": str(candidate), "version": current_version}})
                    return
        if not is_windows_admin():
            raise RuntimeError("برای نصب Xray در ProgramData و آماده‌سازی سرویس، برنامه را با Run as administrator اجرا کن.")
        machine = platform.machine().lower()
        if machine not in ("amd64", "x86_64", "arm64", "aarch64", "x86", "i386", "i686"):
            raise RuntimeError(f"معماری ویندوز پشتیبانی نمی‌شود: {machine}")
        offline_package = self._read_offline_archive()
        if offline_package:
            self.say("نصب آفلاین انتخاب شده؛ برای دریافت Xray از اینترنت استفاده نمی‌شود.")
            archive_data = offline_package.read_bytes()
        else:
            if not self.values.get("allow_online_xray", True):
                raise RuntimeError("حالت فقط آفلاین فعال است اما بسته ZIP انتخاب نشده است.")
            if machine in ("amd64", "x86_64"):
                asset_name = "Xray-windows-64.zip"
            elif machine in ("arm64", "aarch64"):
                asset_name = "Xray-windows-arm64-v8a.zip"
            else:
                asset_name = "Xray-windows-32.zip"
            target_version = self.values.get("remote_xray_version") or ""
            release, asset = self._github_latest_xray_asset(asset_name, target_version)
            self.say(f"دریافت Xray رسمی نسخه {release.get('tag_name', 'latest')} از مخزن XTLS/Xray-core...")
            request = urllib.request.Request(asset["browser_download_url"], headers={"User-Agent": "OfficeBridge-Manager/1.3.0"})
            with urllib.request.urlopen(request, timeout=90) as response:
                archive_data = response.read()
            digest = str(asset.get("digest") or "")
            if digest.startswith("sha256:"):
                actual = hashlib.sha256(archive_data).hexdigest()
                if actual.lower() != digest.split(":", 1)[1].lower():
                    raise RuntimeError("SHA-256 فایل Xray با Digest رسمی مطابقت ندارد؛ نصب متوقف شد.")
                self.say("SHA-256 فایل دانلودشده تأیید شد.")
            else:
                self.say("هشدار: GitHub برای این Asset مقدار SHA-256 ارائه نکرده؛ ZIP از HTTPS دریافت شد.")

        WINDOWS_DIR.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(prefix="officebridge-xray-") as temp_dir:
            archive_path = Path(temp_dir) / "xray.zip"
            archive_path.write_bytes(archive_data)
            self._safe_extract_zip(archive_path, temp_dir)
            extracted = Path(temp_dir)
            binary = next((f for f in extracted.rglob("xray.exe") if f.is_file()), None)
            if binary is None:
                raise RuntimeError("فایل xray.exe در بسته رسمی پیدا نشد.")
            self._assert_binary_architecture(binary, machine, windows=True)
            shutil.copy2(binary, WINDOWS_DIR / "xray.exe")
            for source in extracted.rglob("*.dat"):
                if source.is_file():
                    shutil.copy2(source, WINDOWS_DIR / source.name)
            target_binary = WINDOWS_DIR / "xray.exe"
            installed_version = get_xray_version(target_binary)
            self.say(f"Xray نسخه {installed_version} در {target_binary} نصب شد.")
            self.values["xray_path"] = str(target_binary)
            self.data_ready.emit({"windows_xray_installed": {"path": str(target_binary), "version": installed_version}})

    def install_vps_prerequisites(self):
        self.say("بررسی و نصب پیش‌نیازهای پایه VPS...")
        offline_package_selected = bool(str(self.values.get("offline_xray_package") or "").strip())
        _, os_release, _ = self.remote("cat /etc/os-release")
        os_data = {}
        for line in os_release.splitlines():
            if "=" in line:
                key, value = line.split("=", 1)
                os_data[key] = value.strip().strip('"')
        distro = os_data.get("ID", "").lower()
        if distro not in ("debian", "ubuntu"):
            raise RuntimeError(f"این ویزارد فعلاً فقط Debian و Ubuntu را نصب می‌کند؛ سیستم مقصد: {distro or 'unknown'}")
        if os_data.get("VERSION_ID", "").split(".")[0] not in ("11", "12", "22", "24", "25", "26"):
            self.say("هشدار: نسخه سیستم‌عامل خارج از نسخه‌های آزموده‌شده است؛ نصب پایه ادامه می‌یابد اما نیازمند تست بیشتر است.")
        _, uid, _ = self.remote("id -u")
        if uid.strip() != "0":
            raise RuntimeError("برای نصب پیش‌نیازها باید اتصال SSH با دسترسی root باشد.")
        self.remote("command -v systemctl >/dev/null")
        if offline_package_selected:
            self.say("حالت Xray آفلاین: apt update و نصب بسته‌های اینترنتی اجرا نمی‌شود.")
        else:
            self.remote("apt-get update")
            self.remote("DEBIAN_FRONTEND=noninteractive apt-get install -y ca-certificates curl unzip jq iproute2")

        if self.values.get("install_caddy") and not offline_package_selected:
            _, caddy_present, _ = self.remote("command -v caddy 2>/dev/null || true")
            if not caddy_present.strip():
                repo_file = "ubuntu.deb.txt" if distro == "ubuntu" else "debian.deb.txt"
                self.remote("DEBIAN_FRONTEND=noninteractive apt-get install -y gnupg")
                caddy_repo_script = (
                    "set -eu; created_policy=0; "
                    "cleanup_policy(){ if [ \"$created_policy\" = 1 ]; then rm -f /usr/sbin/policy-rc.d; fi; }; "
                    "trap cleanup_policy EXIT; "
                    "if [ ! -e /usr/sbin/policy-rc.d ]; then "
                    "printf '#!/bin/sh\\nexit 101\\n' > /usr/sbin/policy-rc.d; chmod 0755 /usr/sbin/policy-rc.d; created_policy=1; fi; "
                    "install -d -m 0755 /usr/share/keyrings; "
                    "curl -1sLf https://dl.cloudsmith.io/public/caddy/stable/gpg.key | "
                    "gpg --dearmor --yes -o /usr/share/keyrings/caddy-stable-archive-keyring.gpg; "
                    f"curl -1sLf https://dl.cloudsmith.io/public/caddy/stable/{repo_file} "
                    "> /etc/apt/sources.list.d/caddy-stable.list; "
                    "apt-get update; "
                    "DEBIAN_FRONTEND=noninteractive apt-get install -y caddy; "
                    "cleanup_policy; trap - EXIT; "
                    "systemctl disable --now caddy || true"
                )
                self.remote("bash -lc " + shlex.quote(caddy_repo_script))
                self.say("Caddy نصب شد اما عمداً متوقف و غیرفعال باقی ماند تا Caddyfile و پورت‌های موجود بدون تأیید تغییر نکنند.")
            else:
                self.say(f"Caddy از قبل نصب است و دست‌نخورده باقی ماند: {caddy_present.strip()}")
        elif self.values.get("install_caddy") and offline_package_selected:
            self.say("نصب Caddy از مخزن اینترنتی در حالت آفلاین انجام نشد؛ اگر Caddy موجود باشد دست‌نخورده می‌ماند.")

        _, arch, _ = self.remote("uname -m")
        _, current, _ = self.remote("command -v xray 2>/dev/null || true")
        if not current.strip():
            _, officebridge_binary, _ = self.remote("test -x /usr/local/bin/officebridge-xray && echo /usr/local/bin/officebridge-xray || true")
            current = officebridge_binary
        if not current.strip():
            _, xui_binary, _ = self.remote("test -x /usr/local/x-ui/bin/xray-linux-amd64 && echo /usr/local/x-ui/bin/xray-linux-amd64 || true")
            current = xui_binary
        if current.strip():
            self.remote_xray_path = current.strip().splitlines()[0]
            self.say(f"Xray موجود است؛ بدون جایگزینی استفاده می‌شود: {self.remote_xray_path}")
        else:
            arch_name = arch.strip()
            offline_package = self._read_offline_archive()
            if offline_package:
                self.say("Xray روی VPS نصب نیست؛ بسته آفلاین با SHA-256 تأییدشده در کامپیوتر استخراج و منتقل می‌شود.")
                with tempfile.TemporaryDirectory(prefix="officebridge-linux-xray-") as temp_dir:
                    self._safe_extract_zip(offline_package, temp_dir)
                    extracted = Path(temp_dir)
                    binary = next((f for f in extracted.rglob("xray") if f.is_file() and not f.name.endswith(".exe")), None)
                    if binary is None:
                        raise RuntimeError("فایل اجرایی Linux با نام xray در بسته آفلاین پیدا نشد؛ احتمالاً بسته ویندوز انتخاب شده است.")
                    self._assert_binary_architecture(binary, arch_name, windows=False)
                    remote_binary = "/tmp/officebridge-xray-offline-" + self.backup_stamp
                    self.upload_bytes(remote_binary, binary.read_bytes(), "700")
                    self.remote("install -m 0755 " + shlex.quote(remote_binary) + " /usr/local/bin/officebridge-xray && rm -f " + shlex.quote(remote_binary) + " && mkdir -p /usr/local/share/xray")
                    for data_file in extracted.rglob("*.dat"):
                        if data_file.name in ("geoip.dat", "geosite.dat"):
                            self.upload_bytes("/usr/local/share/xray/" + data_file.name, data_file.read_bytes(), "644")
                self.remote_xray_path = "/usr/local/bin/officebridge-xray"
                _, offline_version, _ = self.remote(self.remote_xray_path + " version")
                if "Xray" not in offline_version:
                    raise RuntimeError("فایل منتقل‌شده اجرا شد اما خروجی نسخه Xray معتبر نیست.")
                self.say("Xray از بسته آفلاین روی VPS نصب شد؛ نه apt update و نه دانلود Xray اجرا شد.")
            else:
                if not self.values.get("allow_online_xray", True):
                    raise RuntimeError("حالت فقط آفلاین فعال است اما بسته ZIP انتخاب نشده است.")
                asset_map = {
                    "x86_64": "Xray-linux-64.zip",
                    "aarch64": "Xray-linux-arm64-v8a.zip",
                    "arm64": "Xray-linux-arm64-v8a.zip",
                    "armv7l": "Xray-linux-arm32-v7a.zip",
                    "i386": "Xray-linux-32.zip",
                    "i686": "Xray-linux-32.zip",
                }
                asset = asset_map.get(arch_name)
                if not asset:
                    raise RuntimeError(f"معماری VPS برای نصب خودکار Xray پشتیبانی نمی‌شود: {arch_name}")
                self.say(f"Xray روی VPS پیدا نشد؛ دریافت نسخه رسمی و تأیید هش برای {arch_name}...")
                release, asset_info = self._github_latest_xray_asset(asset)
                download_request = urllib.request.Request(asset_info["browser_download_url"], headers={"User-Agent": "OfficeBridge-Manager/1.3.0"})
                with urllib.request.urlopen(download_request, timeout=120) as response:
                    archive_data = response.read()
                digest = str(asset_info.get("digest") or "")
                if digest.startswith("sha256:"):
                    actual = hashlib.sha256(archive_data).hexdigest()
                    if actual.lower() != digest.split(":", 1)[1].lower():
                        raise RuntimeError("SHA-256 بسته Xray برای VPS با Digest رسمی GitHub مطابقت ندارد؛ نصب متوقف شد.")
                    self.say("SHA-256 بسته Xray برای VPS تأیید شد.")
                else:
                    self.say("هشدار: GitHub برای این بسته Digest منتشر نکرده؛ فایل از HTTPS دریافت شد.")
                remote_archive = "/tmp/officebridge-xray-" + self.backup_stamp + ".zip"
                self.upload_bytes(remote_archive, archive_data, "600")
                script = f"""set -eu
TMP=$(mktemp -d)
trap 'rm -rf \"$TMP\"; rm -f {shlex.quote(remote_archive)}' EXIT
unzip -q {shlex.quote(remote_archive)} -d \"$TMP/unpacked\"
test -x \"$TMP/unpacked/xray\"
install -m 0755 \"$TMP/unpacked/xray\" /usr/local/bin/officebridge-xray
mkdir -p /usr/local/share/xray
for f in geoip.dat geosite.dat; do [ ! -f \"$TMP/unpacked/$f\" ] || install -m 0644 \"$TMP/unpacked/$f\" /usr/local/share/xray/$f; done
/usr/local/bin/officebridge-xray version
"""
                self.remote("bash -lc " + shlex.quote(script))
                self.remote_xray_path = "/usr/local/bin/officebridge-xray"
                self.say(f"Xray مستقل OfficeBridge نسخه {release.get('tag_name', 'latest')} نصب شد؛ فایل‌ها و سرویس X-UI دست‌نخورده باقی ماندند.")
        self.remote(f"test -x {shlex.quote(self.remote_xray_path)}")
        _, version_output, _ = self.remote(f"{shlex.quote(self.remote_xray_path)} version")
        match = re.search(r"Xray\s+([0-9.]+)", version_output)
        if not match:
            raise RuntimeError("نسخه Xray نصب‌شده قابل تشخیص نیست.")
        self.say(f"پیش‌نیازهای پایه آماده‌اند. Xray: {match.group(1)} ({self.remote_xray_path})")
        self.say("هیچ قانون فایروال، Caddyfile، Listener موجود یا تنظیم X-UI تغییر داده نشد.")
        self.data_ready.emit({"vps_prerequisites": {
            "xray_path": self.remote_xray_path,
            "xray_version": match.group(1),
            "caddy_requested": bool(self.values.get("install_caddy")),
        }})

    def apply_safe_ufw_rules(self):
        """Add only explicit TCP allows to an already-active UFW; never enable/flush/change policies."""
        self.say("بررسی وضعیت UFW پیش از هر تغییری...")
        _, status, _ = self.remote("ufw status verbose 2>&1 || true", check=False)
        if "Status: active" not in status:
            raise RuntimeError("UFW فعال نیست یا فایروال دیگری استفاده می‌شود. برای جلوگیری از دستکاری iptables/nftables، هیچ تغییری اعمال نشد.")
        ports = sorted({int(self.values.get("ssh_port") or 22), 80, 443, int(self.values.get("public_port") or 0)})
        ports = [p for p in ports if 1 <= p <= 65535]
        _, before, _ = self.remote("ufw status numbered 2>&1", check=False)
        added = []
        try:
            for port in ports:
                if re.search(rf"\b{port}/tcp\b.*ALLOW", before, re.I):
                    self.say(f"TCP/{port} از قبل مجاز است؛ تغییری انجام نشد.")
                    continue
                self.remote(f"ufw allow {port}/tcp comment 'OfficeBridge Manager' ")
                added.append(port)
                self.say(f"قانون افزایشی TCP/{port} اضافه شد.")
            _, after, _ = self.remote("ufw status numbered 2>&1", check=False)
            missing = [p for p in added if not re.search(rf"\b{p}/tcp\b.*ALLOW", after, re.I)]
            if missing:
                raise RuntimeError("تأیید قوانین افزوده‌شده ناموفق بود: " + ", ".join(map(str, missing)))
            self.say("قوانین بررسی شدند. هیچ قانون موجودی حذف یا بازنویسی نشد و UFW نیز فعال/غیرفعال نشد.")
        except Exception:
            self.say("عملیات ناقص شد؛ فقط قوانین افزوده‌شده در همین اجرا Rollback می‌شوند...")
            for port in reversed(added):
                self.remote(f"ufw --force delete allow {port}/tcp", check=False)
            raise

    def inspect_vps_for_setup(self):
        """Read-only discovery for a fresh or already configured VPS."""
        self.say("در حال بررسی فقط-خواندنی VPS برای راه‌اندازی OfficeBridge...")

        commands = {
            "os_release": "cat /etc/os-release 2>/dev/null || true",
            "architecture": "uname -m 2>/dev/null || true",
            "kernel": "uname -r 2>/dev/null || true",
            "uid": "id -u 2>/dev/null || true",
            "systemd": "command -v systemctl 2>/dev/null || true",
            "xray_path": "if command -v xray >/dev/null 2>&1; then command -v xray; elif test -x /usr/local/x-ui/bin/xray-linux-amd64; then echo /usr/local/x-ui/bin/xray-linux-amd64; else true; fi",
            "caddy_path": "command -v caddy 2>/dev/null || true",
            "xui_path": "command -v x-ui 2>/dev/null || true",
            "listeners": "ss -H -lntup 2>/dev/null || netstat -lntup 2>/dev/null || true",
            "firewall_tools": "for x in ufw firewall-cmd nft iptables; do command -v $x 2>/dev/null; done",
            "portal_config": "test -f /etc/xray-office/portal.json && echo present || echo absent",
            "portal_unit": "test -f /etc/systemd/system/xray-office-portal.service && echo present || echo absent",
            "portal_service": "systemctl is-active xray-office-portal 2>/dev/null || true",
            "caddy_service": "systemctl is-active caddy 2>/dev/null || true",
            "xui_service": "systemctl is-active x-ui 2>/dev/null || true",
            "cert_dir": "test -d /etc/ssl/officebridge && echo present || echo absent",
        }
        commands["cert_file_readable"] = (
            f"test -r {shlex.quote(self.values.get('cert_path', ''))} && echo yes || echo no"
        )
        commands["cert_key_readable"] = (
            f"test -r {shlex.quote(self.values.get('cert_key_path', ''))} && echo yes || echo no"
        )

        result = {}
        for key, command in commands.items():
            _, output, _ = self.remote(command, check=False)
            result[key] = output.strip()

        os_info = {}
        for line in result.get("os_release", "").splitlines():
            if "=" in line:
                k, v = line.split("=", 1)
                os_info[k] = v.strip().strip('"')

        result["os_name"] = os_info.get("PRETTY_NAME", "نامشخص")
        result["os_id"] = os_info.get("ID", "")
        result["os_version"] = os_info.get("VERSION_ID", "")
        result["is_root"] = result.get("uid", "").strip() == "0"
        if result.get("xray_path"):
            self.remote_xray_path = result["xray_path"].splitlines()[0].strip()
            _, remote_version_text, _ = self.remote(
                f"{shlex.quote(self.remote_xray_path)} version", check=False
            )
            version_match = re.search(r"Xray\s+([0-9.]+)", remote_version_text)
            result["xray_version"] = version_match.group(1) if version_match else ""
        result["has_project"] = (
            result.get("portal_config") == "present"
            or result.get("portal_unit") == "present"
        )
        result["is_fresh_candidate"] = not result["has_project"] and not result.get("xray_path")

        self.say(f"سیستم‌عامل: {result['os_name']} | معماری: {result.get('architecture') or 'نامشخص'}")
        self.say(f"دسترسی root: {'بله' if result['is_root'] else 'خیر'}")
        self.say(f"پروژه OfficeBridge موجود: {'بله' if result['has_project'] else 'خیر'}")
        self.say("بررسی فقط‌خواندنی تمام شد؛ هیچ فایلی تغییر نکرده است.")
        self.data_ready.emit({"setup_discovery": result})

    def _detect_caddyfile_path(self):
        _, exec_start, _ = self.remote(
            "systemctl show -p ExecStart --value caddy 2>/dev/null || true",
            check=False
        )
        match = re.search(r"(?:--config(?:=|\s+)|-c\s+)([^ ;}]+)", exec_start)
        path = match.group(1).strip("\"\'") if match else "/etc/caddy/Caddyfile"
        if not path.startswith("/") or ".." in Path(path).parts:
            raise RuntimeError("مسیر Caddyfile از سرویس قابل اعتماد تشخیص داده نشد.")
        return path

    def inspect_caddyfile(self):
        self.say("در حال شناسایی مسیر واقعی Caddyfile از تنظیمات سرویس...")
        path = self._detect_caddyfile_path()
        code, content, error = self.remote(
            f"test -f {shlex.quote(path)} && cat {shlex.quote(path)}",
            check=False
        )
        if code != 0:
            raise RuntimeError(f"Caddyfile در مسیر شناسایی‌شده پیدا نشد: {path}\n{error}")
        self.data_ready.emit({"caddy_file": {"path": path, "content": content}})
        self.say(f"Caddyfile خوانده شد: {path}")

    def save_caddyfile(self):
        path = self._detect_caddyfile_path()
        content = self.remote_content
        if not isinstance(content, str) or not content.strip():
            raise RuntimeError("محتوای Caddyfile خالی است؛ ذخیره متوقف شد.")

        stamp = self.backup_stamp
        temp_path = path + ".officebridge-new-" + stamp
        backup_path = path + ".officebridge-backup-" + stamp
        self.say("در حال بارگذاری نسخه موقت Caddyfile...")
        self.upload(temp_path, content, "600")
        try:
            self.say("اعتبارسنجی نحو Caddyfile قبل از جایگزینی...")
            self.remote(
                f"caddy validate --config {shlex.quote(temp_path)} --adapter caddyfile"
            )
            self.remote(
                f"cp -a {shlex.quote(path)} {shlex.quote(backup_path)} && "
                f"owner=$(stat -c %u {shlex.quote(path)}) && "
                f"group=$(stat -c %g {shlex.quote(path)}) && "
                f"mode=$(stat -c %a {shlex.quote(path)}) && "
                f"install -o \"$owner\" -g \"$group\" -m \"$mode\" {shlex.quote(temp_path)} {shlex.quote(path)}"
            )
            try:
                self.remote("systemctl reload caddy && systemctl is-active --quiet caddy")
            except Exception:
                self.say("Reload ناموفق بود؛ نسخه قبلی Caddyfile بازگردانده می‌شود...")
                rollback_code, rollback_out, rollback_err = self.remote(
                    f"cp -a {shlex.quote(backup_path)} {shlex.quote(path)} && "
                    "systemctl reload caddy && systemctl is-active --quiet caddy",
                    check=False
                )
                if rollback_code != 0:
                    raise RuntimeError(
                        "Reload جدید شکست خورد و بازیابی Caddyfile نیز تأیید نشد. "
                        f"نسخه پشتیبان در {backup_path} است.\n{rollback_err}\n{rollback_out}"
                    )
                raise
            self.say(f"نسخه پشتیبان Caddyfile: {backup_path}")
        finally:
            self.remote(f"rm -f {shlex.quote(temp_path)}", check=False)

    def restore_remote_snapshot(self):
        stamp = str(self.remote_path or "")
        if not re.fullmatch(r"\d{8}-\d{6}", stamp):
            raise RuntimeError("شناسه Snapshot معتبر نیست.")

        backup_dir = f"/root/officebridge-backups/{stamp}"
        self.remote(
            f"test -d {shlex.quote(backup_dir)}"
        )

        # Create a safety snapshot of the current state before restoring.
        safety_stamp = self.backup_stamp
        safety_dir = f"/root/officebridge-backups/{safety_stamp}"
        self.remote(f"mkdir -p {shlex.quote(safety_dir)} && chmod 700 {shlex.quote(safety_dir)}")

        existing = {}
        for path in (REMOTE_CONFIG, REMOTE_UNIT):
            code, _, _ = self.remote(f"test -f {shlex.quote(path)}", check=False)
            existing[path] = code == 0
            if code == 0:
                self.remote(
                    f"cp -a {shlex.quote(path)} "
                    f"{shlex.quote(safety_dir + '/' + Path(path).name)}"
                )

        snapshot_config = backup_dir + "/" + Path(REMOTE_CONFIG).name
        snapshot_unit = backup_dir + "/" + Path(REMOTE_UNIT).name
        has_config, _, _ = self.remote(f"test -f {shlex.quote(snapshot_config)}", check=False)
        has_unit, _, _ = self.remote(f"test -f {shlex.quote(snapshot_unit)}", check=False)
        if has_config != 0 and has_unit != 0:
            raise RuntimeError("این Snapshot فایل قابل بازیابی ندارد.")

        if has_config == 0:
            self.remote(
                f"{shlex.quote(self.remote_xray_path)} run -test -config {shlex.quote(snapshot_config)}"
            )

        was_active, _, _ = self.remote(
            "systemctl is-active --quiet xray-office-portal",
            check=False
        )
        try:
            if has_config == 0:
                self.remote(f"cp -a {shlex.quote(snapshot_config)} {shlex.quote(REMOTE_CONFIG)}")
            if has_unit == 0:
                self.remote(f"cp -a {shlex.quote(snapshot_unit)} {shlex.quote(REMOTE_UNIT)}")
            self.remote("systemctl daemon-reload")
            if was_active == 0:
                self.remote(
                    "systemctl restart xray-office-portal && "
                    "systemctl is-active --quiet xray-office-portal"
                )
        except Exception:
            self.say("بازیابی با خطا مواجه شد؛ در حال بازگردانی وضعیت قبل از Restore...")
            for path in (REMOTE_CONFIG, REMOTE_UNIT):
                qpath = shlex.quote(path)
                safety_path = shlex.quote(safety_dir + "/" + Path(path).name)
                if existing[path]:
                    self.remote(f"cp -a {safety_path} {qpath}", check=False)
                else:
                    self.remote(f"rm -f {qpath}", check=False)
            self.remote("systemctl daemon-reload", check=False)
            if was_active == 0:
                self.remote("systemctl restart xray-office-portal", check=False)
            raise

        self.say(f"Snapshot {stamp} بازیابی شد. نسخه قبل از Restore در {safety_dir} نگهداری شد.")

    def inspect_remote_service(self):
        self.say("در حال دریافت وضعیت و گزارش سرویس اختصاصی...")
        _, status, _ = self.remote(
            "systemctl status xray-office-portal --no-pager -l 2>&1 || true",
            check=False
        )
        _, logs, _ = self.remote(
            "journalctl -u xray-office-portal -n 80 --no-pager -o short-iso 2>&1 || true",
            check=False
        )
        self.data_ready.emit({
            "service_report": status.strip() + "\n\n===== LAST 80 LOG LINES =====\n" + logs.strip()
        })

    def save_remote_project_file(self):
        path = self._allowed_remote_path(self.remote_path)
        content = self.remote_content
        if not isinstance(content, str) or not content.strip():
            raise RuntimeError("محتوای خالی ذخیره نمی‌شود.")

        if path == REMOTE_CONFIG:
            try:
                json.loads(content)
            except json.JSONDecodeError as error:
                raise RuntimeError(
                    f"JSON معتبر نیست؛ خط {error.lineno}، ستون {error.colno}: {error.msg}"
                )

        if path == REMOTE_UNIT:
            required = ("[Unit]", "[Service]", "ExecStart=")
            missing = [item for item in required if item not in content]
            if missing:
                raise RuntimeError(
                    "فایل systemd ناقص است؛ موارد لازم: " + ", ".join(missing)
                )

        stamp = self.backup_stamp
        temp_path = path + ".officebridge-new-" + stamp
        backup_dir = "/root/officebridge-backups/" + stamp
        backup_path = backup_dir + "/" + Path(path).name

        self.say(f"در حال آماده‌سازی نسخه جدید {path} ...")
        self.remote(f"mkdir -p {shlex.quote(REMOTE_DIR)}")
        had_old_file, _, _ = self.remote(
            f"test -f {shlex.quote(path)}",
            check=False
        )
        self.upload(temp_path, content, "600" if path == REMOTE_CONFIG else "644")

        try:
            if path == REMOTE_CONFIG:
                self.remote(
                    f"{shlex.quote(self.remote_xray_path)} run -test -config {shlex.quote(temp_path)}"
                )

            self.remote(
                f"mkdir -p {shlex.quote(backup_dir)} && chmod 700 {shlex.quote(backup_dir)} && "
                f"if [ -f {shlex.quote(path)} ]; then "
                f"cp -a {shlex.quote(path)} {shlex.quote(backup_path)}; fi && "
                f"mv -f {shlex.quote(temp_path)} {shlex.quote(path)}"
            )

            if path == REMOTE_UNIT:
                self.remote("systemctl daemon-reload")

            _, active, _ = self.remote(
                "systemctl is-active --quiet xray-office-portal",
                check=False
            )
            if active == 0:
                try:
                    self.remote("systemctl restart xray-office-portal && "
                                "systemctl is-active --quiet xray-office-portal")
                except Exception:
                    self.say("اعمال فایل شکست خورد؛ در حال بازگردانی نسخه پشتیبان...")
                    if had_old_file == 0:
                        self.remote(
                            f"cp -a {shlex.quote(backup_path)} {shlex.quote(path)}"
                        )
                    else:
                        self.remote(f"rm -f {shlex.quote(path)}")
                    if path == REMOTE_UNIT:
                        self.remote("systemctl daemon-reload", check=False)
                    self.remote("systemctl restart xray-office-portal", check=False)
                    raise

            self.say(f"نسخه قبلی در صورت وجود در این مسیر نگهداری شد: {backup_path}")
        finally:
            self.remote(f"rm -f {shlex.quote(temp_path)}", check=False)

    def delete_remote_project_file(self):
        path = self._allowed_remote_path(self.remote_path)
        exists, _, _ = self.remote(
            f"test -f {shlex.quote(path)}",
            check=False
        )
        if exists != 0:
            self.say(f"فایل از قبل وجود ندارد: {path}")
            return

        stamp = self.backup_stamp
        backup_dir = "/root/officebridge-backups/" + stamp
        backup_path = backup_dir + "/" + Path(path).name

        self.say("سرویس اختصاصی متوقف و غیرفعال می‌شود تا فایل حذف‌شده در Restart بعدی استفاده نشود.")
        self.remote(
            "systemctl disable --now xray-office-portal",
            check=False
        )
        self.remote(
            f"mkdir -p {shlex.quote(backup_dir)} && chmod 700 {shlex.quote(backup_dir)} && "
            f"if [ -f {shlex.quote(path)} ]; then "
            f"cp -a {shlex.quote(path)} {shlex.quote(backup_path)} && "
            f"rm -f {shlex.quote(path)}; fi"
        )
        if path == REMOTE_UNIT:
            self.remote("systemctl daemon-reload")
        self.say(f"در صورت وجود فایل، نسخه پشتیبان اینجاست: {backup_path}")

    def remove_remote_project(self):
        stamp = self.backup_stamp
        backup_dir = "/root/officebridge-backups/" + stamp
        self.say("توقف و غیرفعال‌سازی فقط سرویس xray-office-portal...")
        self.remote("systemctl disable --now xray-office-portal", check=False)

        commands = [
            f"mkdir -p {shlex.quote(backup_dir)} && chmod 700 {shlex.quote(backup_dir)}"
        ]
        for path in (REMOTE_CONFIG, REMOTE_UNIT):
            qpath = shlex.quote(path)
            qbackup = shlex.quote(backup_dir + "/" + Path(path).name)
            commands.append(
                f"if [ -f {qpath} ]; then cp -a {qpath} {qbackup} && rm -f {qpath}; fi"
            )
        commands.extend([
            "systemctl daemon-reload",
            f"rmdir {shlex.quote(REMOTE_DIR)} 2>/dev/null || true"
        ])
        self.remote(" && ".join(commands))
        self.say(f"پشتیبان فایل‌های موجود در این مسیر نگهداری شد: {backup_dir}")
        self.say("هیچ فایل دیگری از X-UI، سنایی، Caddy یا تنظیمات شبکه حذف نشده است.")

    # --------------------------------------------------------
    # Validation
    # --------------------------------------------------------

    def validate(self):
        self.say("Validating configuration and local environment...")

        v = self.values

        profiles = _effective_profiles(v)
        for profile in profiles:
            target = profile["target_host"]
            try:
                parsed_target_ip = ipaddress.ip_address(target)
                if parsed_target_ip.version != 4:
                    raise RuntimeError(f"در این نسخه مقصد IPv6 برای پروفایل «{profile['name']}» پشتیبانی نمی‌شود.")
            except ValueError:
                if not re.fullmatch(r"(?=.{1,253}$)(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)(?:\.(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?))*", target):
                    raise RuntimeError(f"آدرس مقصد پروفایل «{profile['name']}» معتبر نیست: {target}")
            for key in ("target_port", "local_port"):
                if not 1 <= int(profile[key]) <= 65535:
                    raise RuntimeError(f"پورت نامعتبر در پروفایل {profile['name']}: {key}")

        for key in ("public_port", "ssh_port"):
            if not 1 <= int(v[key]) <= 65535:
                raise RuntimeError(f"Invalid port: {key}")
        if any(p["local_port"] == v["public_port"] for p in profiles):
            raise RuntimeError("پورت عمومی VLESS نباید با پورت محلی هیچ پروفایلی یکسان باشد.")

        xray = Path(v["xray_path"])

        if not xray.is_file():
            raise RuntimeError(
                f"Xray executable not found:\n{xray}"
            )

        self.say("Checking Windows Xray version...")

        local_version = get_xray_version(xray)

        self.say(f"Windows Xray version: {local_version}")

        for profile in profiles:
            self.say(f"Checking office service {profile['name']}: {profile['target_host']}:{profile['target_port']}...")
            try:
                with socket.create_connection((profile["target_host"], profile["target_port"]), timeout=6):
                    pass
            except OSError as error:
                raise RuntimeError(f"Windows cannot reach profile «{profile['name']}»: {error}")
            self.say(f"TCP check successful: {profile['name']}")

    def remote_preflight(self):
        self.say("Checking VPS prerequisites...")

        self.remote('test "$(id -u)" = "0"')
        self.remote(f"test -x {shlex.quote(self.remote_xray_path)}")
        self.remote(f"test -r {shlex.quote(self.values['cert_path'])}")
        self.remote(f"test -r {shlex.quote(self.values['cert_key_path'])}")
        self.remote("command -v systemctl >/dev/null")
        self.remote("command -v ss >/dev/null")
        self.remote("command -v curl >/dev/null")

        _, version_output, _ = self.remote(
            f"{shlex.quote(self.remote_xray_path)} version"
        )

        match = re.search(r"Xray\s+([0-9.]+)", version_output)

        if not match:
            raise RuntimeError("Cannot identify VPS Xray version.")

        remote_version = match.group(1)

        local_version = get_xray_version(Path(self.values["xray_path"]))
        if remote_version != local_version:
            raise RuntimeError(
                f"نسخه Xray دو سمت یکسان نیست. ویندوز: {local_version}، VPS: {remote_version}. "
                "هر دو سمت را با ویزارد به نسخه سازگار به‌روزرسانی کن."
            )

        self.say(f"VPS Xray version: {remote_version}; matched with Windows.")

        self.remote(f"mkdir -p {REMOTE_DIR} && chmod 700 {REMOTE_DIR}")

        # Check whether the currently occupied ports belong to our service.
        active_code, _, _ = self.remote(
            "systemctl is-active --quiet xray-office-portal",
            check=False
        )

        self.old_service_active = active_code == 0

        _, pid_output, _ = self.remote(
            "systemctl show -p MainPID --value xray-office-portal",
            check=False
        )

        main_pid = pid_output.strip() if self.old_service_active else "0"

        profile_ports = [p["local_port"] for p in _effective_profiles(self.values)]
        for port in [self.values["public_port"]] + profile_ports:
            _, listeners, _ = self.remote(
                f"ss -H -lntp 'sport = :{port}'",
                check=False
            )

            if listeners.strip():
                expected = f"pid={main_pid},"

                if not self.old_service_active or expected not in listeners:
                    raise RuntimeError(
                        f"Port {port} is already occupied by another "
                        f"process. Refusing to modify it.\n{listeners}"
                    )

        self.say("VPS prerequisites passed.")

    # --------------------------------------------------------
    # Portal deployment
    # --------------------------------------------------------

    def deploy_portal(self):
        self.say("Generating VPS Portal configuration...")

        v = self.values

        config = make_portal_config(v)

        remote_temp_config = (
            REMOTE_CONFIG + ".new-" + self.backup_stamp
        )

        remote_temp_unit = (
            REMOTE_UNIT + ".new-" + self.backup_stamp
        )

        unit = f"""[Unit]
Description=Xray Office Reverse Portal
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=root
WorkingDirectory={REMOTE_DIR}
ExecStart={self.remote_xray_path} run -config {REMOTE_CONFIG}
Restart=on-failure
RestartSec=5
LimitNOFILE=65535

[Install]
WantedBy=multi-user.target
"""

        self.upload(remote_temp_config, config, "600")
        self.upload(remote_temp_unit, unit, "644")

        self.say("Testing VPS Portal configuration...")

        self.remote(
            f"{shlex.quote(self.remote_xray_path)} run -test -config {shlex.quote(remote_temp_config)}"
        )

        # Record whether previous files existed.
        code, _, _ = self.remote(
            f"test -f {REMOTE_CONFIG}",
            check=False
        )
        self.had_old_config = code == 0

        code, _, _ = self.remote(
            f"test -f {REMOTE_UNIT}",
            check=False
        )
        self.had_old_unit = code == 0

        backup_config = (
            REMOTE_CONFIG + ".bak-" + self.backup_stamp
        )
        backup_unit = (
            REMOTE_UNIT + ".bak-" + self.backup_stamp
        )

        # Back up only OfficeBridge-owned files.
        backup_command = (
            f"if [ -f {REMOTE_CONFIG} ]; then "
            f"cp -a {REMOTE_CONFIG} {backup_config}; fi; "
            f"if [ -f {REMOTE_UNIT} ]; then "
            f"cp -a {REMOTE_UNIT} {backup_unit}; fi"
        )

        self.remote(backup_command)

        try:
            self.say("Installing Portal files...")

            self.remote(
                f"mv {remote_temp_config} {REMOTE_CONFIG} && "
                f"mv {remote_temp_unit} {REMOTE_UNIT}"
            )

            self.remote(
                "systemctl daemon-reload && "
                "systemctl enable xray-office-portal && "
                "systemctl restart xray-office-portal && "
                "systemctl is-active --quiet xray-office-portal"
            )

            self.say("VPS Portal service is active.")

        except Exception:
            self.say("Portal startup failed. Attempting rollback...")

            if self.had_old_config:
                self.remote(
                    f"cp -a {backup_config} {REMOTE_CONFIG}",
                    check=False
                )
            else:
                self.remote(
                    f"rm -f {REMOTE_CONFIG}",
                    check=False
                )

            if self.had_old_unit:
                self.remote(
                    f"cp -a {backup_unit} {REMOTE_UNIT}",
                    check=False
                )
            else:
                self.remote(
                    f"rm -f {REMOTE_UNIT}",
                    check=False
                )

            self.remote("systemctl daemon-reload", check=False)

            if self.old_service_active:
                self.remote(
                    "systemctl restart xray-office-portal",
                    check=False
                )
            else:
                self.remote(
                    "systemctl stop xray-office-portal",
                    check=False
                )

            raise

        port_patterns = "|".join(str(port) for port in [v["public_port"]] + [p["local_port"] for p in _effective_profiles(v)])
        self.remote(f"ss -lntp | grep -E ':(" + port_patterns + ")\\b'")

    # --------------------------------------------------------
    # Windows Bridge deployment
    # --------------------------------------------------------

    def deploy_windows(self):
        self.say("Preparing Windows OfficeBridge directory...")

        bridge_config = make_bridge_config(self.values)

        WINDOWS_DIR.mkdir(parents=True, exist_ok=True)

        source = Path(self.values["xray_path"])

        if source.resolve() != WINDOWS_XRAY.resolve():
            shutil.copy2(source, WINDOWS_XRAY)

        # Preserve the previous local configuration.
        if WINDOWS_CONFIG.exists():
            backup = WINDOWS_CONFIG.with_name(
                f"office-bridge.json.bak-{self.backup_stamp}"
            )
            shutil.copy2(WINDOWS_CONFIG, backup)
            self.say(f"Previous Windows config backed up: {backup}")

        temporary = WINDOWS_CONFIG.with_suffix(".json.new")

        temporary.write_text(
            bridge_config,
            encoding="ascii"
        )

        self.say("Testing Windows Bridge configuration...")

        result = subprocess.run(
            [
                str(WINDOWS_XRAY),
                "run",
                "-test",
                "-config",
                str(temporary)
            ],
            capture_output=True,
            text=True,
            timeout=30
        )

        output = result.stdout + result.stderr

        if output.strip():
            self.say(output.strip())

        if result.returncode != 0:
            raise RuntimeError(
                "Windows Bridge configuration test failed."
            )

        temporary.replace(WINDOWS_CONFIG)

        self.say("Windows Bridge configuration is valid.")

    # --------------------------------------------------------
    # Windows scheduled task
    # --------------------------------------------------------

    def install_windows_task(self):
        self.say("Creating Windows startup task...")

        # Stop only the previous OfficeBridge task/process.
        script = rf"""
$ErrorActionPreference = 'Stop'

$taskName = '{TASK_NAME}'
$exe = '{WINDOWS_XRAY}'
$config = '{WINDOWS_CONFIG}'
$dir = '{WINDOWS_DIR}'

$existing = Get-ScheduledTask -TaskName $taskName `
    -ErrorAction SilentlyContinue

if ($existing) {{
    Stop-ScheduledTask -TaskName $taskName `
        -ErrorAction SilentlyContinue
}}

Get-CimInstance Win32_Process -Filter "Name='xray.exe'" |
    Where-Object {{
        $_.CommandLine -and $_.CommandLine.Contains($config)
    }} |
    ForEach-Object {{
        Stop-Process -Id $_.ProcessId -Force `
            -ErrorAction SilentlyContinue
    }}

Start-Sleep -Seconds 1

$action = New-ScheduledTaskAction `
    -Execute $exe `
    -Argument ('run -config "' + $config + '"') `
    -WorkingDirectory $dir

$trigger = New-ScheduledTaskTrigger -AtStartup

$principal = New-ScheduledTaskPrincipal `
    -UserId 'SYSTEM' `
    -LogonType ServiceAccount `
    -RunLevel Highest

$settings = New-ScheduledTaskSettingsSet `
    -StartWhenAvailable `
    -RestartCount 10 `
    -RestartInterval (New-TimeSpan -Minutes 1) `
    -MultipleInstances IgnoreNew `
    -ExecutionTimeLimit ([TimeSpan]::Zero)

Register-ScheduledTask `
    -TaskName $taskName `
    -Action $action `
    -Trigger $trigger `
    -Principal $principal `
    -Settings $settings `
    -Description 'OfficeBridge Xray Reverse Tunnel' `
    -Force | Out-Null

Start-ScheduledTask -TaskName $taskName

Start-Sleep -Seconds 3

$state = (Get-ScheduledTask -TaskName $taskName).State

if ($state -ne 'Running') {{
    $info = Get-ScheduledTaskInfo -TaskName $taskName
    throw "OfficeBridge task state: $state; LastTaskResult: $($info.LastTaskResult)"
}}

Write-Output "OfficeBridge task state: $state"
"""

        output = run_powershell(script)

        if output:
            self.say(output)

        if "Running" not in output:
            raise RuntimeError(
                "Windows OfficeBridge scheduled task did not start."
            )

        self.say("Windows Bridge task is running.")

    # --------------------------------------------------------
    # End-to-end test
    # --------------------------------------------------------

    def test_end_to_end(self):
        profiles = _effective_profiles(self.values)
        self.say("Testing each enabled profile through the reverse tunnel...")
        failures = []
        for profile in profiles:
            url = f"http://127.0.0.1:{profile['local_port']}/"
            self.say(f"HTTP probe for {profile['name']} via {url}")
            last_error = ""
            for attempt in range(1, 4):
                command = f"curl -sS -D - -o /dev/null --max-time 12 {shlex.quote(url)}"
                code, output, error = self.remote(command, check=False)
                if code == 0 and re.search(r"HTTP/\d(?:\.\d)?\s+\d{3}", output):
                    self.say(f"HTTP tunnel test successful: {profile['name']}")
                    self.say(output)
                    break
                last_error = output + "\n" + error
                if attempt < 3:
                    self.sleep_between_tests()
            else:
                failures.append(f"{profile['name']}: {last_error}")
        if failures:
            raise RuntimeError("Some profile tests failed:\n" + "\n".join(failures))
        self.say("All configured profile checks completed.")

    def sleep_between_tests(self):
        import time
        time.sleep(3)

    # --------------------------------------------------------
    # Full deployment
    # --------------------------------------------------------

    def deploy(self):
        self.say("Starting OfficeBridge deployment...")

        if not is_windows_admin():
            raise RuntimeError(
                "Please run OfficeBridge Manager as Administrator."
            )

        self.validate()
        self.remote_preflight()

        self.deploy_windows()
        self.deploy_portal()

        self.install_windows_task()
        self.test_end_to_end()

        self.say("All deployment checks completed.")


# ============================================================
# GUI
# ============================================================

class MainWindow(QMainWindow):

    def __init__(self):
        super().__init__()

        self.setWindowTitle(APP_NAME + " " + APP_VERSION)
        self.resize(1120, 930)

        self.worker = None
        self.active_mode = None
        self.remote_files = {}
        self.remote_data_loaded = False
        self.remote_xray_path = REMOTE_XRAY
        self.remote_xray_version = ""
        self.remote_status_base = "هنوز اطلاعاتی از VPS خوانده نشده است."

        central = QWidget()
        self.setCentralWidget(central)
        outer_layout = QVBoxLayout(central)
        self.main_tabs = QTabWidget()
        outer_layout.addWidget(self.main_tabs)

        management_page = QWidget()
        management_layout = QVBoxLayout(management_page)
        scroll_area = QScrollArea()
        scroll_area.setWidgetResizable(True)
        content_widget = QWidget()
        root = QVBoxLayout(content_widget)
        scroll_area.setWidget(content_widget)
        management_layout.addWidget(scroll_area)
        self.main_tabs.addTab(management_page, "مدیریت و تنظیمات")

        title = QLabel(
            "OfficeBridge Manager\n"
            "مدیریت و راه‌اندازی تونل Reverse دفتر"
        )

        title.setAlignment(Qt.AlignCenter)
        title.setStyleSheet(
            "font-size: 19px; font-weight: bold; padding: 12px;"
        )

        root.addWidget(title)

        # VPS / SSH
        server_box = QGroupBox("تنظیمات VPS و SSH")
        server_form = QFormLayout(server_box)

        self.host = QLineEdit()
        self.host.setPlaceholderText("IP یا دامنه VPS")
        self.ssh_port = self.spin(22)

        self.username = QLineEdit("root")

        self.auth_mode = QComboBox()
        self.auth_mode.addItem("کلید SSH یا Agent", "key")
        self.auth_mode.addItem("رمز عبور", "password")

        self.password = QLineEdit()
        self.password.setEchoMode(QLineEdit.Password)

        self.ssh_key = QLineEdit()

        key_row = QHBoxLayout()
        key_row.addWidget(self.ssh_key)

        key_button = QPushButton("انتخاب")
        key_button.setToolTip('انتخاب فایل کلید خصوصی SSH از روی همین رایانه.')
        key_button.clicked.connect(self.choose_ssh_key)
        key_row.addWidget(key_button)

        self.add_help_row(server_form, "آدرس VPS", self.host, "آدرس IP یا نام دامنه سرور مجازی مقصد؛ برنامه برای اتصال SSH از این نشانی استفاده می‌کند.")
        self.add_help_row(server_form, "پورت SSH", self.ssh_port, "پورت سرویس SSH روی VPS؛ مقدار رایج 22 است، مگر اینکه روی سرور تغییر داده شده باشد.")
        self.add_help_row(server_form, "نام کاربری SSH", self.username, "حسابی که برنامه با آن به VPS وصل می‌شود. عملیات نصب فعلی به دسترسی مدیریتی root نیاز دارد.")
        self.add_help_row(server_form, "روش احراز هویت", self.auth_mode, "روش ورود به SSH را انتخاب می‌کند: کلید خصوصی/Agent یا رمز عبور.")
        self.add_help_row(server_form, "رمز عبور", self.password, "رمز حساب SSH؛ فقط وقتی روش احراز هویت روی رمز عبور باشد فعال می‌شود.")
        self.add_help_row(server_form, "کلید خصوصی SSH", key_row, "مسیر فایل کلید خصوصی برای ورود بدون رمز یا با کلید. کلید عمومی متناظر باید روی VPS مجاز شده باشد.")

        root.addWidget(server_box)

        setup_row = QHBoxLayout()
        self.setup_wizard_button = QPushButton("راه‌اندازی هوشمند VPS جدید / بررسی سرور")
        self.setup_wizard_button.setToolTip(
            "وضعیت VPS را فقط می‌خواند، خام یا ازقبل‌پیکربندی‌شده بودن آن را تشخیص می‌دهد، "
            "پورت‌ها و سرویس‌های موجود را بررسی می‌کند و مقادیر پیشنهادی را برای بازبینی آماده می‌سازد. "
            "این مرحله هیچ تغییری روی VPS اعمال نمی‌کند."
        )
        self.setup_wizard_button.clicked.connect(self.open_setup_wizard)
        setup_row.addWidget(self.setup_wizard_button)
        setup_row.addWidget(self.help_label(
            "راهنمای راه‌اندازی هوشمند",
            "برای VPS خام، مقادیر اولیه پیشنهادی تولید می‌کند. برای VPS موجود، ابتدا وضعیت را کشف می‌کند و از بازنویسی تنظیمات موجود خودداری می‌کند. نصب واقعی فقط با دکمه Deploy و پس از بررسی پیش‌نیازها انجام می‌شود."
        ))
        setup_row.addStretch(1)
        root.addLayout(setup_row)

        # Remote OfficeBridge project management
        remote_box = QGroupBox("مدیریت تنظیمات OfficeBridge روی VPS")
        remote_layout = QVBoxLayout(remote_box)
        remote_layout.addWidget(self.help_heading("راهنمای مدیریت VPS", "این قسمت فقط فایل‌ها و سرویس اختصاصی OfficeBridge را روی VPS می‌خواند یا مدیریت می‌کند؛ فایل‌های X-UI، سنایی و Caddy جزو فایل‌های قابل مدیریت این قسمت نیستند."))

        remote_top = QHBoxLayout()
        self.remote_file = QComboBox()
        self.remote_file.addItem(REMOTE_CONFIG, REMOTE_CONFIG)
        self.remote_file.addItem(REMOTE_UNIT, REMOTE_UNIT)
        self.remote_file.setToolTip("مشخص می‌کند کدام‌یک از دو فایل اختصاصی OfficeBridge خوانده، ذخیره یا حذف شود.")
        self.remote_file.currentIndexChanged.connect(self.on_remote_file_changed)

        self.inspect_button = QPushButton("خواندن وضعیت و فایل‌ها از VPS")
        self.inspect_button.setToolTip('اتصال به VPS، خواندن وضعیت سرویس و محتوای فایل\u200cهای اختصاصی و فهرست Snapshotها.')
        self.inspect_button.clicked.connect(self.inspect_remote)

        remote_top.addWidget(self.help_label("فایل اختصاصی", "فایل portal.json تنظیمات Xray Portal است؛ فایل service واحد Systemd است که نحوه اجرای سرویس را تعریف می‌کند."))
        remote_top.addWidget(self.remote_file, 1)
        remote_top.addWidget(self.inspect_button)
        remote_layout.addLayout(remote_top)

        self.remote_status = QLabel("هنوز اطلاعاتی از VPS خوانده نشده است.")
        self.remote_status.setWordWrap(True)
        remote_layout.addWidget(self.remote_status)

        snapshot_row = QHBoxLayout()
        self.snapshot_selector = QComboBox()
        self.snapshot_selector.setMinimumWidth(240)
        self.snapshot_selector.setToolTip("شناسه زمانی Snapshot موردنظر برای بازیابی.")
        self.restore_snapshot_button = QPushButton("بازیابی Snapshot")
        self.restore_snapshot_button.setToolTip('جایگزینی فایل\u200cهای فعلی OfficeBridge با Snapshot انتخاب\u200cشده؛ قبل از بازیابی از وضعیت فعلی نیز نسخه پشتیبان می\u200cگیرد.')
        self.restore_snapshot_button.clicked.connect(self.restore_remote_snapshot)
        snapshot_row.addWidget(self.help_label("نسخه‌های پشتیبان VPS", "Snapshotهای ذخیره‌شده از فایل‌های اختصاصی OfficeBridge. بازیابی، فایل موجود را جایگزین می‌کند و پیش از آن از وضعیت فعلی نیز نسخه پشتیبان می‌گیرد."))
        snapshot_row.addWidget(self.snapshot_selector, 1)
        snapshot_row.addWidget(self.restore_snapshot_button)
        remote_layout.addLayout(snapshot_row)

        # Structured JSON editor: discover all inbounds/clients and expose fields.
        self.structured_box = QGroupBox("پیکربندی موجود Xray روی VPS — ویرایش فایل portal.json")
        structured_layout = QVBoxLayout(self.structured_box)
        structured_layout.addWidget(self.help_heading("راهنمای ویرایش گرافیکی", "پس از خواندن portal.json، می‌توان Inbound و Client را انتخاب کرد و فیلدهای شناخته‌شده را بدون دست‌کاری دستی JSON تغییر داد. تغییرات ابتدا فقط در ویرایشگر محلی اعمال می‌شوند؛ برای ارسال به VPS باید فایل را ذخیره کنید."))

        selectors = QHBoxLayout()
        self.inbound_selector = QComboBox()
        self.inbound_selector.setMinimumWidth(220)
        self.inbound_selector.setToolTip("Inbound موردنظر را برای مشاهده یا ویرایش فیلدهای پشتیبانی‌شده انتخاب کن.")
        self.client_selector = QComboBox()
        self.client_selector.setMinimumWidth(220)
        self.client_selector.setToolTip("Client داخل Inbound انتخاب‌شده را مشخص می‌کند؛ UUID و Reverse Tag آن در فرم پایین نمایش داده می‌شود.")
        selectors.addWidget(self.help_label("Inbound / تنظیم", "یکی از ورودی‌های تعریف‌شده در آرایه inbounds فایل JSON را انتخاب می‌کند. فیلدهای پایین بر اساس همین ورودی پر می‌شوند."))
        selectors.addWidget(self.inbound_selector, 1)
        selectors.addWidget(self.help_label("Client / UUID", "یکی از Clientهای ورودی انتخاب‌شده را مشخص می‌کند. UUID و Reverse Tag مربوط به همین Client نمایش داده می‌شوند."))
        selectors.addWidget(self.client_selector, 1)
        structured_layout.addLayout(selectors)

        self.endpoint_selector = QComboBox()
        self.endpoint_selector.setMinimumWidth(300)
        self.endpoint_selector.setToolTip("Endpointهای شناسایی‌شده در JSON را فهرست می‌کند. انتخاب آن‌ها برای شناسایی است و همه موارد از فرم ساختاری قابل ویرایش نیستند.")
        structured_layout.addWidget(self.help_label("آدرس‌ها و پورت‌های شناسایی‌شده", "فهرست Endpointهایی که برنامه از ساختار JSON تشخیص داده است. انتخاب یک مورد برای مشاهده/شناسایی آن است؛ همه انواع Endpoint لزوماً از فرم گرافیکی قابل ویرایش نیستند."))
        structured_layout.addWidget(self.endpoint_selector)
        
        # Connect selector signals only after all selector widgets exist.
        self.inbound_selector.currentIndexChanged.connect(self.populate_structured_fields)
        self.client_selector.currentIndexChanged.connect(self.populate_structured_fields)
        self.endpoint_selector.currentIndexChanged.connect(self.on_endpoint_selected)

        fields_box = QGroupBox("فیلدهای Inbound و Client انتخاب‌شده در فایل موجود")
        fields_form = QFormLayout(fields_box)
        fields_form.addRow(self.help_label("راهنمای فیلدهای Inbound و Client", "فیلدهای این قسمت از Inbound و Client انتخاب‌شده خوانده می‌شوند. تغییرات پس از فشردن «اعمال فیلدها روی JSON» در متن JSON منعکس می‌شوند."), QLabel(""))
        self.field_tag = QLineEdit()
        self.field_listen = QLineEdit()
        self.field_port = self.spin(2443)
        self.field_protocol = QLineEdit()
        self.field_network = QLineEdit()
        self.field_security = QLineEdit()
        self.field_uuid = QLineEdit()
        self.field_reverse_tag = QLineEdit()
        self.field_server_name = QLineEdit()
        self.field_cert_path = QLineEdit()
        self.field_key_path = QLineEdit()

        self.add_help_row(fields_form, "Tag", self.field_tag, "نام داخلی این Inbound در Xray. برای ارجاع در قوانین Routing و تشخیص ورودی استفاده می‌شود؛ باید با ارجاع‌های دیگر هماهنگ باشد.")
        self.add_help_row(fields_form, "Listen / IP", self.field_listen, "آدرسی که سرویس روی آن گوش می‌دهد. 0.0.0.0 یعنی همه رابط‌های شبکه؛ 127.0.0.1 یعنی فقط دسترسی محلی همان سرور.")
        self.add_help_row(fields_form, "Port", self.field_port, "شماره پورتی که این Inbound روی آن گوش می‌دهد. پورت باید آزاد باشد و با فایروال و سایر سرویس‌ها تداخل نداشته باشد.")
        self.add_help_row(fields_form, "Protocol", self.field_protocol, "پروتکل Inbound در Xray؛ برای نمونه vless. مقدار را فقط در صورت آشنایی با ساختار و سازگاری سایر تنظیمات تغییر دهید.")
        self.add_help_row(fields_form, "Network", self.field_network, "نوع انتقال اتصال در streamSettings؛ مانند tcp یا raw. باید با نوع اتصال سمت مقابل سازگار باشد.")
        self.add_help_row(fields_form, "Security", self.field_security, "لایه امنیتی streamSettings؛ مثلاً tls یا مقدار خالی/none. تنظیم آن باید با گواهی و کلاینت‌ها هماهنگ باشد.")
        self.add_help_row(fields_form, "Client UUID", self.field_uuid, "شناسه یکتای Client انتخاب‌شده. سمت مقابل باید دقیقاً از UUID متناظر استفاده کند.")
        self.add_help_row(fields_form, "Reverse Tag", self.field_reverse_tag, "برچسب مقصد Reverse که در تنظیمات reverse همین Client ثبت می‌شود. باید با tag مربوط به reverse در ساختار Portal هماهنگ باشد.")
        self.add_help_row(fields_form, "TLS Server Name", self.field_server_name, "نامی که در تنظیمات TLS به‌عنوان serverName استفاده می‌شود؛ در صورت استفاده از TLS باید با گواهی و نام مورد انتظار کلاینت سازگار باشد.")
        self.add_help_row(fields_form, "Certificate File", self.field_cert_path, "مسیر فایل گواهی TLS روی VPS. این مسیر باید از دید کاربر اجراکننده Xray قابل خواندن باشد.")
        self.add_help_row(fields_form, "Private Key File", self.field_key_path, "مسیر فایل کلید خصوصی متناظر با گواهی TLS روی VPS. این فایل محرمانه است و نباید منتشر یا در اختیار دیگران قرار گیرد.")
        structured_layout.addWidget(fields_box)

        structured_actions = QHBoxLayout()
        self.apply_fields_button = QPushButton("اعمال فیلدها روی JSON")
        self.apply_fields_button.setToolTip('اعمال مقادیر فرم گرافیکی روی JSON محلیِ در حال ویرایش؛ هنوز روی VPS ذخیره نمی\u200cشود.')
        self.apply_fields_button.clicked.connect(self.apply_structured_fields)
        self.refresh_fields_button = QPushButton("بازخوانی فیلدها از JSON")
        self.refresh_fields_button.setToolTip('دور انداختن مقادیر فرم گرافیکیِ نمایش\u200cداده\u200cشده و خواندن دوباره آن\u200cها از متن JSON فعلی.')
        self.refresh_fields_button.clicked.connect(self.reload_structured_from_editor)
        self.compare_deploy_button = QPushButton("مقایسه با تنظیمات Deploy")
        self.compare_deploy_button.setToolTip('مقایسه JSON فعلی VPS با فایلی که فرم Deploy با مقادیر فعلی تولید می\u200cکند.')
        self.compare_deploy_button.clicked.connect(self.compare_with_deploy_config)
        structured_actions.addWidget(self.apply_fields_button)
        structured_actions.addWidget(self.refresh_fields_button)
        structured_actions.addWidget(self.compare_deploy_button)
        structured_layout.addLayout(structured_actions)

        self.config_diff = QTextEdit()
        self.config_diff.setReadOnly(True)
        self.config_diff.setMaximumHeight(110)
        self.config_diff.setPlaceholderText("خلاصه تغییرات فیلدها پس از اعمال در این قسمت نمایش داده می‌شود.")
        structured_layout.addWidget(self.help_label("پیش‌نمایش تغییرات", "Diff تغییرات ساختار JSON را پس از اعمال فیلدهای گرافیکی نشان می‌دهد؛ این پیش‌نمایش به‌تنهایی چیزی را روی VPS ذخیره نمی‌کند."))
        structured_layout.addWidget(self.config_diff)

        remote_layout.addWidget(self.structured_box)

        self.json_tree = QTreeWidget()
        self.json_tree.setHeaderLabels(["ساختار JSON", "مقدار"])
        self.json_tree.setMaximumHeight(220)
        remote_layout.addWidget(self.help_label("نمای درختی ساختار JSON", "نمای سلسله‌مراتبی و فقط‌خواندنی از ساختار JSON برای پیدا کردن کلیدها و مقادیر."))
        remote_layout.addWidget(self.json_tree)

        self.remote_editor = QTextEdit()
        self.remote_editor.setAcceptRichText(False)
        self.remote_editor.setPlaceholderText(
            "JSON خام فایل انتخاب‌شده؛ تغییرات گرافیکی در این قسمت نیز منعکس می‌شود..."
        )
        self.remote_editor.setMinimumHeight(210)
        remote_layout.addWidget(self.help_label("ویرایشگر JSON پیشرفته", "متن کامل فایل انتخاب‌شده. برای تغییرات پیشرفته می‌توان JSON را مستقیم ویرایش کرد؛ هنگام ذخیره، اعتبار JSON بررسی می‌شود."))
        remote_layout.addWidget(self.remote_editor)

        remote_buttons = QHBoxLayout()
        self.remote_save_button = QPushButton("اعتبارسنجی و ذخیره فایل")
        self.remote_save_button.setToolTip('اعتبارسنجی و ذخیره فایل انتخاب\u200cشده روی VPS؛ نسخه قبلی در صورت وجود پشتیبان\u200cگیری می\u200cشود.')
        self.remote_save_button.clicked.connect(self.save_remote_file)
        self.remote_delete_button = QPushButton("حذف فایل انتخاب‌شده")
        self.remote_delete_button.setToolTip('حذف فقط فایل اختصاصی انتخاب\u200cشده؛ سرویس اختصاصی متوقف و غیرفعال می\u200cشود و فایل موجود پشتیبان\u200cگیری می\u200cشود.')
        self.remote_delete_button.clicked.connect(self.delete_remote_file)
        self.remote_remove_all_button = QPushButton("حذف کامل OfficeBridge از VPS")
        self.remote_remove_all_button.setToolTip('حذف دو فایل اختصاصی Portal و واحد Systemd و توقف سرویس اختصاصی؛ عملیات مخرب و نیازمند تأیید است.')
        self.remote_remove_all_button.clicked.connect(self.remove_remote_project)
        self.remote_status_button = QPushButton("وضعیت و Log سرویس")
        self.remote_status_button.setToolTip('نمایش وضعیت Systemd و ۸۰ خط آخر گزارش سرویس اختصاصی.')
        self.remote_status_button.clicked.connect(self.inspect_remote_service)

        remote_buttons.addWidget(self.remote_save_button)
        remote_buttons.addWidget(self.remote_delete_button)
        remote_buttons.addWidget(self.remote_remove_all_button)
        remote_buttons.addWidget(self.remote_status_button)
        remote_layout.addLayout(remote_buttons)

        self.remote_save_button.setEnabled(False)
        self.remote_delete_button.setEnabled(False)
        self.remote_remove_all_button.setEnabled(False)
        self.restore_snapshot_button.setEnabled(False)
        self.structured_box.setEnabled(False)

        root.addWidget(remote_box)

        # Tunnel settings
        tunnel_box = QGroupBox("تنظیمات اتصال VPS")
        tunnel_form = QFormLayout(tunnel_box)
        tunnel_form.addRow(self.help_label(
            "تنظیمات مشترک VPS و تونل",
            "این بخش فقط پورت عمومی VLESS و مسیر گواهی TLS سمت VPS را نگه می‌دارد. مقصدهای داخل دفتر، UUID اختصاصی و پورت محلی هر سرویس در بخش «پروفایل‌های سرویس‌های شبکه دفتر» تعریف می‌شوند تا تنظیمات تکراری و متناقض نداشته باشیم."
        ), QLabel(""))

        self.uuid_edit = QLineEdit(str(uuid.uuid4()))

        uuid_row = QHBoxLayout()
        uuid_row.addWidget(self.uuid_edit)

        uuid_button = QPushButton("تولید UUID")
        uuid_button.setToolTip('تولید UUID تصادفی جدید برای کانفیگ تونل.')
        uuid_button.clicked.connect(
            lambda: self.uuid_edit.setText(str(uuid.uuid4()))
        )

        uuid_row.addWidget(uuid_button)

        self.public_port = self.spin(2443)
        self.local_port = self.spin(18080)

        self.crm_ip = QLineEdit()
        self.crm_ip.setPlaceholderText("IP یا نام میزبان سرویس داخل دفتر")
        self.crm_port = self.spin(800)

        self.cert_path = QLineEdit()
        self.cert_path.setPlaceholderText("/etc/ssl/officebridge/fullchain.pem")

        self.cert_key_path = QLineEdit()
        self.cert_key_path.setPlaceholderText("/etc/ssl/officebridge/privkey.pem")

        self.add_help_row(tunnel_form, "پورت عمومی Portal", self.public_port, "پورتی که Portal روی VPS برای اتصال ورودی گوش می‌دهد و در کانفیگ سمت ویندوز نیز استفاده می‌شود. باید از بیرون قابل دسترسی و روی VPS آزاد باشد.")
        self.add_help_row(tunnel_form, "مسیر گواهی TLS", self.cert_path, "مسیر کامل فایل گواهی روی VPS؛ فایل باید موجود و برای Xray قابل خواندن باشد.")
        self.add_help_row(tunnel_form, "مسیر کلید خصوصی TLS", self.cert_key_path, "مسیر کامل کلید خصوصی گواهی روی VPS؛ فایل باید موجود و محرمانه باقی بماند.")

        root.addWidget(tunnel_box)

        # Windows settings
        windows_box = QGroupBox("تنظیمات ویندوز")
        windows_form = QFormLayout(windows_box)
        windows_form.addRow(self.help_label("راهنمای تنظیمات ویندوز", "این بخش مسیر نسخه محلی Xray را مشخص می‌کند؛ برنامه آن را بررسی و در صورت نیاز در محل اختصاصی OfficeBridge کپی می‌کند."), QLabel(""))

        self.xray_path = QLineEdit()
        self.xray_path.setPlaceholderText("در صورت خالی بودن، ویزارد نسخه رسمی Xray را دریافت می‌کند.")

        xray_row = QHBoxLayout()
        xray_row.addWidget(self.xray_path)

        xray_button = QPushButton("انتخاب Xray")
        xray_button.setToolTip('انتخاب فایل xray.exe از روی ویندوز.')
        xray_button.clicked.connect(self.choose_xray)

        xray_row.addWidget(xray_button)

        self.add_help_row(windows_form, "مسیر فایل اجرایی Xray", xray_row, "مسیر xray.exe در ویندوز. برنامه نسخه آن را بررسی می‌کند و فایل لازم را در پوشه اختصاصی OfficeBridge کپی می‌کند.")

        root.addWidget(windows_box)

        # Windows service profiles
        profiles_box = QGroupBox("پروفایل‌های سرویس‌های شبکه دفتر")
        profiles_layout = QVBoxLayout(profiles_box)
        profiles_layout.addWidget(self.help_heading(
            "راهنمای پروفایل‌ها",
            "هر پروفایل یک مقصد TCP در شبکه دفتر را تعریف می‌کند؛ مانند CRM یا رابط وب NVR. برای هر پروفایل یک UUID و پورت محلی Portal مستقل ساخته می‌شود. اگر دامنه عمومی وارد شود، Caddy برای دسترسی وب به آن استفاده می‌شود. پروفایل بدون دامنه فقط Listener تونل را می‌سازد و دسترسی مستقیم عمومی TCP در این نسخه پیکربندی نمی‌شود."
        ))
        profile_top = QHBoxLayout()
        self.profile_selector = QComboBox()
        self.profile_selector.setMinimumWidth(240)
        self.profile_selector.currentIndexChanged.connect(self.load_selected_profile)
        profile_top.addWidget(self.help_label("پروفایل", "پروفایل سرویس موردنظر را برای مشاهده یا ویرایش انتخاب کن."))
        profile_top.addWidget(self.profile_selector, 1)
        self.profile_enabled = QComboBox()
        self.profile_enabled.addItem("فعال", True)
        self.profile_enabled.addItem("غیرفعال", False)
        profile_top.addWidget(self.profile_enabled)
        profiles_layout.addLayout(profile_top)

        profile_form = QFormLayout()
        self.profile_name = QLineEdit()
        self.profile_domain = QLineEdit()
        self.profile_target_host = QLineEdit()
        self.profile_target_port = self.spin(80)
        self.profile_local_port = self.spin(18081)
        self.profile_uuid = QLineEdit()
        self.profile_notes = QLineEdit()
        self.add_help_row(profile_form, "نام نمایشی", self.profile_name, "نام دلخواه برای شناسایی سرویس؛ مثلاً دوربین انبار یا حسابداری.")
        self.add_help_row(profile_form, "دامنه عمومی (اختیاری)", self.profile_domain, "دامنه‌ای که قرار است در Caddy به پورت محلی همین پروفایل هدایت شود؛ مثلاً service.example.com.")
        self.add_help_row(profile_form, "IP یا Host مقصد در دفتر", self.profile_target_host, "آدرس واقعی سرویس داخل شبکه دفتر. می‌تواند IPv4 یا نام DNS داخلی باشد.")
        self.add_help_row(profile_form, "پورت مقصد", self.profile_target_port, "پورت سرویس روی دستگاه یا سرور داخلی؛ مثل 80، 443 یا پورت اختصاصی نرم‌افزار.")
        self.add_help_row(profile_form, "پورت محلی Portal", self.profile_local_port, "پورت اختصاصی روی VPS که Caddy به آن Reverse Proxy می‌کند و Portal آن را به تونل متناظر متصل می‌کند. باید با پورت پروفایل‌های دیگر متفاوت باشد.")
        self.add_help_row(profile_form, "UUID پروفایل", self.profile_uuid, "شناسه اختصاصی این مسیر؛ با دکمه تولید ساخته می‌شود و در سمت Portal و Bridge باید یکسان باشد.")
        self.add_help_row(profile_form, "توضیحات", self.profile_notes, "یادداشت آزاد برای مشخص‌کردن محل یا کاربرد سرویس.")
        profiles_layout.addLayout(profile_form)

        profile_buttons = QHBoxLayout()
        self.profile_new_button = QPushButton("پروفایل جدید")
        self.profile_new_button.clicked.connect(self.new_profile)
        self.profile_save_button = QPushButton("ذخیره / تغییر پروفایل")
        self.profile_save_button.clicked.connect(self.save_profile)
        self.profile_delete_button = QPushButton("حذف پروفایل")
        self.profile_delete_button.clicked.connect(self.delete_profile)
        self.profile_uuid_button = QPushButton("تولید UUID")
        self.profile_uuid_button.clicked.connect(lambda: self.profile_uuid.setText(str(uuid.uuid4())))
        self.profile_read_windows_button = QPushButton("خواندن کانفیگ فعلی ویندوز")
        self.profile_read_windows_button.clicked.connect(self.read_windows_profiles)
        self.profile_buttons = [self.profile_new_button, self.profile_save_button, self.profile_delete_button, self.profile_uuid_button, self.profile_read_windows_button]
        profile_buttons.addWidget(self.profile_new_button)
        profile_buttons.addWidget(self.profile_save_button)
        profile_buttons.addWidget(self.profile_delete_button)
        profile_buttons.addWidget(self.profile_uuid_button)
        profile_buttons.addWidget(self.profile_read_windows_button)
        profiles_layout.addLayout(profile_buttons)
        root.addWidget(profiles_box)

        # Caddy management
        caddy_box = QGroupBox("مدیریت Caddy و دامنه‌ها (Reverse Proxy)")
        caddy_layout = QVBoxLayout(caddy_box)
        caddy_layout.addWidget(self.help_heading(
            "راهنمای Caddy",
            "این قسمت Caddyfile واقعی را از VPS و از مسیر اعلام‌شده در ExecStart سرویس Caddy می‌خواند. تغییرات ابتدا در ویرایشگر محلی انجام می‌شوند؛ پیش از جایگزینی، caddy validate اجرا می‌شود و قبل از Reload نسخه پشتیبان ساخته می‌شود."
        ))
        caddy_row = QHBoxLayout()
        self.caddy_path_label = QLabel("مسیر Caddyfile هنوز خوانده نشده است.")
        self.caddy_path_label.setWordWrap(True)
        self.caddy_read_button = QPushButton("خواندن Caddyfile از VPS")
        self.caddy_read_button.clicked.connect(self.inspect_caddy)
        caddy_row.addWidget(self.caddy_path_label, 1)
        caddy_row.addWidget(self.caddy_read_button)
        caddy_layout.addLayout(caddy_row)

        caddy_site_row = QHBoxLayout()
        self.caddy_site_selector = QComboBox()
        self.caddy_site_selector.setMinimumWidth(220)
        self.caddy_site_selector.currentIndexChanged.connect(self.load_caddy_site_fields)
        self.caddy_domain_edit = QLineEdit()
        self.caddy_proxy_edit = QLineEdit()
        self.caddy_site_apply_button = QPushButton("اعمال مقصد در Caddyfile")
        self.caddy_site_apply_button.clicked.connect(self.apply_caddy_site_fields)
        self.caddy_new_site_button = QPushButton("دامنه جدید")
        self.caddy_new_site_button.clicked.connect(self.new_caddy_site)
        self.caddy_profile_button = QPushButton("گرفتن دامنه و پورت از پروفایل")
        self.caddy_profile_button.clicked.connect(self.use_profile_for_caddy)
        caddy_site_row.addWidget(self.help_label("دامنه موجود", "بلوک‌های ساده دامنه در Caddyfile شناسایی می‌شوند. انتخاب دامنه، مقصد reverse_proxy آن را در فرم نمایش می‌دهد."))
        caddy_site_row.addWidget(self.caddy_site_selector, 1)
        caddy_site_row.addWidget(self.help_label("دامنه", "آدرس سایت یا دامنه‌ای که Caddy درخواست آن را دریافت می‌کند."))
        caddy_site_row.addWidget(self.caddy_domain_edit, 1)
        caddy_site_row.addWidget(self.help_label("مقصد Reverse Proxy", "مقصدی که Caddy درخواست را به آن هدایت می‌کند؛ در معماری ما معمولاً 127.0.0.1 به‌همراه پورت محلی Portal است."))
        caddy_site_row.addWidget(self.caddy_proxy_edit, 1)
        caddy_site_row.addWidget(self.caddy_site_apply_button)
        caddy_site_row.addWidget(self.caddy_new_site_button)
        caddy_site_row.addWidget(self.caddy_profile_button)
        caddy_layout.addLayout(caddy_site_row)

        self.caddy_editor = QTextEdit()
        self.caddy_editor.setAcceptRichText(False)
        self.caddy_editor.setMinimumHeight(190)
        self.caddy_editor.setPlaceholderText("Caddyfile خوانده‌شده از VPS در اینجا نمایش داده می‌شود...")
        caddy_layout.addWidget(self.caddy_editor)
        caddy_actions = QHBoxLayout()
        self.caddy_save_button = QPushButton("اعتبارسنجی، ذخیره و Reload Caddy")
        self.caddy_save_button.clicked.connect(self.save_caddy)
        self.caddy_save_button.setEnabled(False)
        caddy_actions.addWidget(self.caddy_save_button)
        self.caddy_generate_button = QPushButton("ساخت Caddyfile از پروفایل‌ها")
        self.caddy_generate_button.clicked.connect(self.generate_caddy_from_profiles)
        caddy_actions.addWidget(self.caddy_generate_button)
        caddy_actions.addWidget(self.help_label("نکته امنیتی", "این عملیات فقط Caddyfile تشخیص‌داده‌شده را تغییر می‌دهد؛ هیچ قانون فایروال یا فایل Xray را تغییر نمی‌دهد. اگر Caddyfile شامل ساختارهای پیچیده یا import باشد، پیش از ذخیره تغییرات را دستی بازبینی کن."))
        caddy_layout.addLayout(caddy_actions)
        root.addWidget(caddy_box)

        self.profiles = []
        self.load_profiles()
        self.caddy_remote_path = None
        self.caddy_site_blocks = []

        # Safety note
        note = QLabel(
            "توجه: این برنامه فقط سرویس اختصاصی OfficeBridge را مدیریت می‌کند. "
            "به تنظیمات V2RayN، سنایی، X-UI و DFR دست نمی‌زند. "
            "پروفایل‌های فعال در ساخت کانفیگ Bridge و Portal استفاده می‌شوند؛ Caddyfile فقط از بخش مستقل Caddy مدیریت می‌شود."
        )

        note.setWordWrap(True)
        note.setStyleSheet(
            "background: #e8f1fb; padding: 9px; color: #17365d;"
        )

        root.addWidget(note)

        # Buttons
        buttons = QHBoxLayout()

        self.test_button = QPushButton("تست اتصال SSH")
        self.test_button.setToolTip('فقط اتصال SSH و احراز هویت با VPS را آزمایش می\u200cکند؛ تنظیمات تونل را Deploy نمی\u200cکند.')
        self.test_button.clicked.connect(self.test_ssh)

        self.deploy_button = QPushButton("راه‌اندازی / به‌روزرسانی")
        self.deploy_button.setToolTip('اعتبارسنجی پیش\u200cنیازها، ساخت/به\u200cروزرسانی Portal روی VPS، ساخت Bridge ویندوز و تنظیم اجرای خودکار آن را انجام می\u200cدهد.')
        self.deploy_button.clicked.connect(self.start_deployment)

        buttons.addWidget(self.test_button)
        buttons.addWidget(self.deploy_button)

        root.addLayout(buttons)

        # Logs
        root.addWidget(self.help_label("گزارش عملیات", "خروجی مراحل اتصال، بررسی پیش‌نیازها، Deploy، ذخیره، بازیابی و خطاها در این قسمت ثبت می‌شود."))

        self.output = QTextEdit()
        self.output.setReadOnly(True)
        self.output.setMinimumHeight(190)

        root.addWidget(self.output)

        self.auth_mode.currentIndexChanged.connect(
            self.update_auth_visibility
        )

        self.update_auth_visibility()
        self.build_setup_wizard_tab()

    # --------------------------------------------------------

    def build_setup_wizard_tab(self):
        page = QWidget()
        layout = QVBoxLayout(page)
        heading = QLabel("ویزارد نصب و راه‌اندازی OfficeBridge")
        heading.setStyleSheet("font-size: 18px; font-weight: bold; padding: 8px;")
        heading.setAlignment(Qt.AlignCenter)
        layout.addWidget(heading)
        intro = QLabel(
            "این ویزارد نصب محلی ویندوز و VPS را مرحله‌به‌مرحله مدیریت می‌کند. "
            "ابتدا فقط بررسی انجام می‌شود؛ نصب و تغییرات سرور فقط با اقدام صریح شما شروع خواهد شد. "
            "پروفایل مقصد ویندوز را همین‌جا تعریف کن و بسته ZIP آفلاین Xray را با SHA-256 وارد کن. بلوک‌های Caddy از پروفایل‌ها ساخته می‌شوند و Caddy پس از دسترسی DNS و ACME گواهی را خودکار صادر/تمدید می‌کند. قانون فایروال فقط به UFW فعال افزوده می‌شود؛ iptables/nftables عمداً خودکار بازنویسی نمی‌شوند."
        )
        intro.setWordWrap(True)
        layout.addWidget(intro)

        target_row = QHBoxLayout()
        target_row.addWidget(QLabel("مقصد راه‌اندازی:"))
        self.wizard_target = QComboBox()
        self.wizard_target.addItem("کامپیوتر ویندوزی دفتر", "windows")
        self.wizard_target.addItem("VPS لینوکسی", "vps")
        self.wizard_target.addItem("هر دو سمت (ابتدا VPS)", "both")
        target_row.addWidget(self.wizard_target, 1)
        layout.addLayout(target_row)

        win_box = QGroupBox("تعریف تنظیمات ویندوز دفتر در همین ویزارد")
        win_form = QFormLayout(win_box)
        self.wiz_profile_selector = QComboBox()
        for profile in self.profiles:
            self.wiz_profile_selector.addItem(str(profile.get("name", "بدون نام")), profile.get("id"))
        self.wiz_profile_selector.currentIndexChanged.connect(self.load_wizard_profile)
        win_form.addRow("پروفایل‌های ذخیره‌شده", self.wiz_profile_selector)
        self.wiz_profile_name = QLineEdit("سرویس دفتر")
        self.wiz_profile_domain = QLineEdit(); self.wiz_profile_domain.setPlaceholderText("اختیاری: service.example.com")
        self.wiz_profile_host = QLineEdit(); self.wiz_profile_host.setPlaceholderText("IP یا hostname داخلی سرویس")
        self.wiz_profile_target_port = QSpinBox(); self.wiz_profile_target_port.setRange(1,65535); self.wiz_profile_target_port.setValue(80)
        self.wiz_profile_local_port = QSpinBox(); self.wiz_profile_local_port.setRange(1,65535); self.wiz_profile_local_port.setValue(18081)
        self.wiz_profile_uuid = QLineEdit(str(uuid.uuid4()))
        self.wiz_profile_enabled = QCheckBox("فعال باشد"); self.wiz_profile_enabled.setChecked(True)
        win_form.addRow("نام پروفایل", self.wiz_profile_name)
        win_form.addRow("دامنه عمومی (اختیاری)", self.wiz_profile_domain)
        win_form.addRow("IP / Host مقصد در دفتر", self.wiz_profile_host)
        win_form.addRow("پورت مقصد", self.wiz_profile_target_port)
        win_form.addRow("پورت محلی Portal", self.wiz_profile_local_port)
        win_form.addRow("UUID", self.wiz_profile_uuid)
        win_form.addRow("وضعیت", self.wiz_profile_enabled)
        if self.profiles:
            self.load_wizard_profile(0)
        wizard_profile_actions = QHBoxLayout()
        wiz_new_btn = QPushButton("پروفایل جدید")
        wiz_new_btn.clicked.connect(self.new_wizard_profile)
        wiz_uuid_btn = QPushButton("تولید UUID جدید")
        wiz_uuid_btn.clicked.connect(lambda: self.wiz_profile_uuid.setText(str(uuid.uuid4())))
        wiz_save_btn = QPushButton("ذخیره / ویرایش پروفایل")
        wiz_save_btn.clicked.connect(self.save_wizard_profile)
        wizard_profile_actions.addWidget(wiz_new_btn); wizard_profile_actions.addWidget(wiz_uuid_btn); wizard_profile_actions.addWidget(wiz_save_btn)
        win_form.addRow(wizard_profile_actions)
        layout.addWidget(win_box)

        offline_box = QGroupBox("نصب آفلاین Xray برای ویندوز یا VPS")
        offline_form = QFormLayout(offline_box)
        self.offline_package_path = QLineEdit(); self.offline_package_path.setPlaceholderText("بسته ZIP رسمی Xray متناسب با معماری مقصد")
        offline_pick_row = QHBoxLayout(); offline_pick_row.addWidget(self.offline_package_path)
        offline_pick = QPushButton("انتخاب بسته ZIP")
        offline_pick.clicked.connect(self.choose_offline_xray_package)
        offline_pick_row.addWidget(offline_pick)
        self.offline_sha256 = QLineEdit(); self.offline_sha256.setPlaceholderText("SHA-256 معتبر از منبع مستقل")
        self.offline_only_checkbox = QCheckBox("فقط آفلاین؛ در صورت نبود بسته دانلود اینترنتی انجام نشود")
        offline_form.addRow("بسته Xray", offline_pick_row)
        offline_form.addRow("SHA-256", self.offline_sha256)
        offline_form.addRow("سیاست نصب", self.offline_only_checkbox)
        layout.addWidget(offline_box)

        self.wizard_caddy_checkbox = QCheckBox("در صورت نبود Caddy، نصب آن هم بررسی شود (بدون تغییر Caddyfile)")
        self.wizard_caddy_checkbox.setChecked(True)
        self.wizard_caddy_checkbox.setToolTip("اگر Caddy نصب نباشد، بسته رسمی آن از مخزن Cloudsmith نصب می‌شود؛ سرویس پس از نصب متوقف می‌ماند و هیچ Caddyfile یا Listener موجودی تغییر نمی‌کند. اگر Caddy از قبل نصب باشد، دست‌نخورده باقی می‌ماند.")
        self.wizard_caddy_checkbox.setEnabled(True)
        layout.addWidget(self.wizard_caddy_checkbox)

        actions = QHBoxLayout()
        self.wizard_check_button = QPushButton("۱. بررسی سیستم انتخاب‌شده")
        self.wizard_check_button.clicked.connect(self.run_wizard_discovery)
        self.wizard_install_button = QPushButton("۲. نصب پیش‌نیازهای لازم")
        self.wizard_install_button.clicked.connect(self.run_wizard_install)
        self.wizard_deploy_button = QPushButton("۳. پیکربندی و تست ارتباط")
        self.wizard_deploy_button.clicked.connect(self.run_wizard_deploy)
        self.wizard_firewall_button = QPushButton("۴. افزودن قوانین امن UFW")
        self.wizard_firewall_button.clicked.connect(self.run_wizard_firewall)
        actions.addWidget(self.wizard_check_button)
        actions.addWidget(self.wizard_install_button)
        actions.addWidget(self.wizard_deploy_button)
        actions.addWidget(self.wizard_firewall_button)
        layout.addLayout(actions)

        self.wizard_status = QLabel("هنوز بررسی انجام نشده است.")
        self.wizard_status.setWordWrap(True)
        layout.addWidget(self.wizard_status)
        self.wizard_report = QTextEdit()
        self.wizard_report.setReadOnly(True)
        self.wizard_report.setPlaceholderText("نتیجه تشخیص، نصب پیش‌نیازها و آزمون‌های نهایی اینجا نمایش داده می‌شود...")
        layout.addWidget(self.wizard_report, 1)
        wizard_scroll = QScrollArea()
        wizard_scroll.setWidgetResizable(True)
        wizard_scroll.setWidget(page)
        self.main_tabs.addTab(wizard_scroll, "ویزارد نصب و راه‌اندازی")

    def choose_offline_xray_package(self):
        path, _ = QFileDialog.getOpenFileName(self, "انتخاب بسته آفلاین Xray", "", "ZIP archive (*.zip)")
        if path:
            self.offline_package_path.setText(path)
            try:
                digest = hashlib.sha256(Path(path).read_bytes()).hexdigest()
                self.offline_sha256.setText(digest)
                self.append_wizard_log("SHA-256 محاسبه‌شده: " + digest + " — پیش از نصب با هش رسمی/معتبر تطبیق بده.")
            except Exception as error:
                QMessageBox.warning(self, "خواندن بسته", str(error))

    def load_wizard_profile(self, index):
        if index < 0 or index >= len(self.profiles):
            return
        item = self.profiles[index]
        self.wiz_profile_name.setText(str(item.get("name", "")))
        self.wiz_profile_domain.setText(str(item.get("domain", "")))
        self.wiz_profile_host.setText(str(item.get("target_host", "")))
        self.wiz_profile_target_port.setValue(int(item.get("target_port", 80)))
        self.wiz_profile_local_port.setValue(int(item.get("local_port", 18081)))
        self.wiz_profile_uuid.setText(str(item.get("uuid", "")))
        self.wiz_profile_enabled.setChecked(bool(item.get("enabled", True)))

    def new_wizard_profile(self):
        self.wiz_profile_selector.setCurrentIndex(-1)
        self.wiz_profile_name.setText("سرویس جدید")
        self.wiz_profile_domain.clear()
        self.wiz_profile_host.clear()
        self.wiz_profile_target_port.setValue(80)
        used = {int(x.get("local_port", 0)) for x in self.profiles}
        self.wiz_profile_local_port.setValue(next((p for p in range(18081,18150) if p not in used),18150))
        self.wiz_profile_uuid.setText(str(uuid.uuid4()))
        self.wiz_profile_enabled.setChecked(True)

    def save_wizard_profile(self):
        name, host, domain = self.wiz_profile_name.text().strip(), self.wiz_profile_host.text().strip(), self.wiz_profile_domain.text().strip()
        if not name or not host:
            QMessageBox.warning(self, "پروفایل ناقص", "نام و IP/Host مقصد الزامی است."); return
        try:
            profile_uuid = str(uuid.UUID(self.wiz_profile_uuid.text().strip()))
            if domain and not re.fullmatch(r"[A-Za-z0-9*.-]+(?::\d+)?", domain):
                raise ValueError("دامنه معتبر نیست؛ scheme مانند https:// وارد نکن.")
            selected = self.wiz_profile_selector.currentIndex()
            current = self.profiles[selected] if 0 <= selected < len(self.profiles) else None
            local_port = self.wiz_profile_local_port.value()
            for i, item in enumerate(self.profiles):
                if i == selected:
                    continue
                if int(item.get("local_port", 0)) == local_port:
                    raise ValueError("پورت محلی قبلاً در پروفایل دیگری استفاده شده است.")
                if str(item.get("uuid", "")) == profile_uuid:
                    raise ValueError("UUID تکراری است.")
            profile_id = str(current.get("id")) if current else (re.sub(r"[^a-zA-Z0-9_-]+", "-", name).strip("-").lower() or str(uuid.uuid4())[:8])
            if any(i != selected and str(item.get("id", "")) == profile_id for i, item in enumerate(self.profiles)):
                raise ValueError("شناسه داخلی پروفایل تکراری است؛ نام دیگری انتخاب کن.")
            new_item = {"id": profile_id, "name": name, "domain": domain, "target_host": host,
                "target_port": self.wiz_profile_target_port.value(), "local_port": local_port,
                "uuid": profile_uuid, "notes": (current or {}).get("notes", "Created from setup wizard"),
                "enabled": self.wiz_profile_enabled.isChecked()}
            if current:
                self.profiles[selected] = new_item
            else:
                self.profiles.append(new_item)
            self.persist_profiles()
            self.refresh_profile_selector()
            self.wiz_profile_selector.blockSignals(True)
            self.wiz_profile_selector.clear()
            for profile in self.profiles:
                suffix = " (غیرفعال)" if not profile.get("enabled", True) else ""
                self.wiz_profile_selector.addItem(str(profile.get("name", "بدون نام")) + suffix, profile.get("id"))
            selected_index = next(i for i, item in enumerate(self.profiles) if item.get("id") == profile_id)
            self.wiz_profile_selector.setCurrentIndex(selected_index)
            self.wiz_profile_selector.blockSignals(False)
            self.append_log(f"پروفایل «{name}» از ویزارد ذخیره شد.")
            self.append_wizard_log(f"پروفایل «{name}» ذخیره شد و در Deploy بعدی استفاده می‌شود.")
        except Exception as error:
            QMessageBox.warning(self, "ذخیره پروفایل", str(error))

    def open_setup_wizard(self):
        self.main_tabs.setCurrentIndex(1)

    def run_wizard_discovery(self):
        target = self.wizard_target.currentData()
        if target == "windows":
            self.start_worker("windows_discover")
            return
        if not self.host.text().strip():
            QMessageBox.warning(self, "آدرس VPS", "ابتدا در تب مدیریت، IP یا دامنه VPS را وارد کن.")
            return
        if self.auth_mode.currentData() == "password" and not self.password.text():
            QMessageBox.warning(self, "احراز هویت", "رمز SSH وارد نشده است.")
            return
        self.start_worker("setup_discover")

    def run_wizard_deploy(self):
        if self.wizard_target.currentData() != "both":
            QMessageBox.information(
                self, "انتخاب مقصد",
                "برای پیکربندی و آزمون نهایی، مقصد را روی «هر دو سمت» قرار بده. این مرحله Bridge ویندوز و Portal روی VPS را با هم Deploy می‌کند."
            )
            return
        self.start_deployment()

    def run_wizard_firewall(self):
        if not self.host.text().strip():
            QMessageBox.warning(self, "آدرس VPS", "ابتدا آدرس VPS و دسترسی SSH را در تب مدیریت وارد کن."); return
        ports = sorted({int(self.ssh_port.value()), 80, 443, int(self.public_port.value())})
        answer = QMessageBox.warning(self, "افزودن قوانین UFW", "فقط در صورتی ادامه بده که UFW فایروال فعال VPS باشد. این عملیات فقط اجازه TCP برای پورت‌های زیر را اضافه می‌کند و هیچ قانونی را حذف نمی‌کند:\n\n" + ", ".join(map(str,ports)) + "\n\nUFW فعال/غیرفعال یا policy آن تغییر داده نمی‌شود. اگر UFW فعال نباشد عملیات بدون تغییر متوقف می‌شود. ادامه؟", QMessageBox.Yes | QMessageBox.No)
        if answer == QMessageBox.Yes:
            self.start_worker("firewall_apply")

    def run_wizard_install(self):
        target = self.wizard_target.currentData()
        if target == "windows":
            self.start_worker("windows_install_xray")
            return
        if target == "vps":
            if not self.host.text().strip():
                QMessageBox.warning(self, "آدرس VPS", "ابتدا در تب مدیریت، IP یا دامنه VPS را وارد کن.")
                return
            if self.auth_mode.currentData() == "password" and not self.password.text():
                QMessageBox.warning(self, "احراز هویت", "رمز SSH وارد نشده است.")
                return
            answer = QMessageBox.warning(
                self, "نصب پیش‌نیازهای VPS",
                "در حالت آنلاین، پیش‌نیازهای Debian/Ubuntu بررسی می‌شوند؛ در صورت انتخاب ZIP معتبر و SHA-256، نصب Xray بدون apt update و بدون دانلود اینترنتی انجام می‌شود. نصب Caddy از مخزن اینترنتی در حالت آفلاین انجام نخواهد شد.\n\n"
                "تنظیمات X-UI، Caddyfile، فایروال و پورت‌های موجود تغییر نمی‌کنند. ادامه می‌دهی؟",
                QMessageBox.Yes | QMessageBox.No
            )
            if answer == QMessageBox.Yes:
                self.start_worker("vps_install_prerequisites")
            return
        QMessageBox.information(self, "نصب دوطرفه", "برای تطبیق نسخه‌ها، ابتدا VPS را بررسی و پیش‌نیازهایش را نصب کن؛ سپس Windows را بررسی و Xray هم‌نسخه را نصب کن. در پایان Deploy دوطرفه را اجرا کن.")

    def help_label(self, text, explanation):
        """Create a label with a compact question-mark tooltip marker."""
        container = QWidget()
        layout = QHBoxLayout(container)
        layout.setContentsMargins(0, 0, 0, 0)
        layout.setSpacing(5)

        label = QLabel(text + ":" if text and not text.endswith(":") else text)
        marker = QToolButton()
        marker.setText("?")
        marker.setAutoRaise(True)
        marker.setCursor(Qt.WhatsThisCursor)
        marker.setFixedSize(18, 18)
        marker.setToolTip(explanation)
        marker.setStyleSheet(
            "QToolButton { color: #1769aa; border: 1px solid #8bb8df; "
            "border-radius: 9px; font-weight: bold; padding: 0px; }"
            "QToolButton:hover { background: #e8f3fc; }"
        )
        label.setToolTip(explanation)
        layout.addWidget(label)
        layout.addWidget(marker)
        layout.addStretch(1)
        return container

    def help_heading(self, text, explanation):
        """Create a section heading with its own question-mark tooltip."""
        widget = self.help_label(text, explanation)
        widget.setStyleSheet("font-weight: bold; padding: 3px 0px;")
        return widget

    def add_help_row(self, form, label, field, explanation):
        form.addRow(self.help_label(label, explanation), field)

    def spin(self, value):
        control = QSpinBox()
        control.setRange(1, 65535)
        control.setValue(value)
        return control

    def update_auth_visibility(self):
        password_mode = (
            self.auth_mode.currentData() == "password"
        )

        self.password.setEnabled(password_mode)
        self.ssh_key.setEnabled(not password_mode)

    def choose_ssh_key(self):
        path, _ = QFileDialog.getOpenFileName(
            self,
            "انتخاب کلید SSH"
        )

        if path:
            self.ssh_key.setText(path)

    def choose_xray(self):
        path, _ = QFileDialog.getOpenFileName(
            self,
            "انتخاب Xray",
            filter="Xray executable (xray.exe)"
        )

        if path:
            self.xray_path.setText(path)

    def load_profiles(self):
        loaded = False
        try:
            if PROFILE_FILE.is_file():
                data = json.loads(PROFILE_FILE.read_text(encoding="utf-8"))
                if isinstance(data, list):
                    self.profiles = data
                    loaded = True
        except Exception as error:
            self.append_log(f"پروفایل‌ها خوانده نشدند: {error}")
            self.profiles = []
        if not self.profiles:
            # A distributable build starts with no customer network values.
            self.profiles = []
            if not loaded:
                self.append_log("هنوز پروفایلی تعریف نشده است؛ برای شروع، یک سرویس در بخش پروفایل‌ها بساز.")
        self.refresh_profile_selector()
        if self.profiles:
            self.profile_selector.setCurrentIndex(0)
            self.load_selected_profile(0)

    def persist_profiles(self):
        PROFILE_DIR.mkdir(parents=True, exist_ok=True)
        temp = PROFILE_FILE.with_suffix(".json.new")
        temp.write_text(json.dumps(self.profiles, ensure_ascii=False, indent=2), encoding="utf-8")
        temp.replace(PROFILE_FILE)

    def refresh_profile_selector(self):
        self.profile_selector.blockSignals(True)
        self.profile_selector.clear()
        for item in self.profiles:
            suffix = " (غیرفعال)" if not item.get("enabled", True) else ""
            self.profile_selector.addItem(str(item.get("name", "بدون نام")) + suffix, item.get("id"))
        self.profile_selector.blockSignals(False)

    def load_selected_profile(self, index):
        if index < 0 or index >= len(self.profiles):
            return
        item = self.profiles[index]
        self.profile_name.setText(str(item.get("name", "")))
        self.profile_domain.setText(str(item.get("domain", "")))
        self.profile_target_host.setText(str(item.get("target_host", "")))
        self.profile_target_port.setValue(int(item.get("target_port", 80)))
        self.profile_local_port.setValue(int(item.get("local_port", 18081)))
        self.profile_uuid.setText(str(item.get("uuid", "")))
        self.profile_notes.setText(str(item.get("notes", "")))
        self.profile_enabled.setCurrentIndex(0 if item.get("enabled", True) else 1)

    def new_profile(self):
        self.profile_selector.setCurrentIndex(-1)
        self.profile_name.clear()
        self.profile_domain.clear()
        self.profile_target_host.clear()
        self.profile_target_port.setValue(80)
        used = {int(x.get("local_port", 0)) for x in self.profiles}
        candidate = next((p for p in range(18081, 18150) if p not in used), 18081)
        self.profile_local_port.setValue(candidate)
        self.profile_uuid.setText(str(uuid.uuid4()))
        self.profile_notes.clear()
        self.profile_enabled.setCurrentIndex(0)

    def save_profile(self):
        name = self.profile_name.text().strip()
        target = self.profile_target_host.text().strip()
        domain = self.profile_domain.text().strip()
        if not name or not target:
            QMessageBox.warning(self, "پروفایل ناقص", "نام پروفایل و IP/Host مقصد الزامی است.")
            return
        try:
            uuid_value = str(uuid.UUID(self.profile_uuid.text().strip()))
        except ValueError:
            QMessageBox.warning(self, "UUID نامعتبر", "UUID معتبر وارد کن یا UUID جدید بساز.")
            return
        if domain and not re.fullmatch(r"[A-Za-z0-9*.-]+(?::\d+)?", domain):
            QMessageBox.warning(self, "دامنه نامعتبر", "دامنه باید hostname معتبر باشد؛ scheme مانند https:// وارد نکن.")
            return
        current_index = self.profile_selector.currentIndex()
        current_id = self.profiles[current_index].get("id") if 0 <= current_index < len(self.profiles) else None
        profile_id = current_id or re.sub(r"[^a-zA-Z0-9_-]+", "-", name).strip("-").lower() or str(uuid.uuid4())[:8]
        new_item = {
            "id": profile_id,
            "name": name,
            "domain": domain,
            "target_host": target,
            "target_port": self.profile_target_port.value(),
            "local_port": self.profile_local_port.value(),
            "uuid": uuid_value,
            "notes": self.profile_notes.text().strip(),
            "enabled": self.profile_enabled.currentData() is True
        }
        for i, old in enumerate(self.profiles):
            if i != current_index and str(old.get("id", "")) == profile_id:
                QMessageBox.warning(self, "شناسه تکراری", "نام این پروفایل شناسه داخلی تکراری تولید می‌کند؛ نام دیگری انتخاب کن.")
                return
            if i != current_index and int(old.get("local_port", 0)) == new_item["local_port"]:
                QMessageBox.warning(self, "تداخل پورت", "پورت محلی این پروفایل با پروفایل دیگری تکراری است.")
                return
            if i != current_index and str(old.get("uuid", "")) == uuid_value:
                QMessageBox.warning(self, "UUID تکراری", "برای هر پروفایل UUID مستقل لازم است.")
                return
        if current_id:
            self.profiles[current_index] = new_item
        else:
            self.profiles.append(new_item)
        try:
            self.persist_profiles()
        except Exception as error:
            QMessageBox.critical(self, "ذخیره پروفایل", str(error))
            return
        self.refresh_profile_selector()
        self.profile_selector.setCurrentIndex(next(i for i, x in enumerate(self.profiles) if x["id"] == profile_id))
        self.append_log(f"پروفایل «{name}» ذخیره شد. برای اعمال روی VPS و ویندوز، Deploy را پس از بازبینی انجام بده. اگر دامنه یا پورت محلی تغییر کرده، بلوک متناظر Caddy را هم جداگانه به‌روزرسانی و Reload کن.")

    def delete_profile(self):
        index = self.profile_selector.currentIndex()
        if index < 0 or index >= len(self.profiles):
            return
        item = self.profiles[index]
        answer = QMessageBox.question(self, "حذف پروفایل", f"پروفایل «{item.get('name')}» حذف شود؟\n\nدر Deploy بعدی مسیر آن از Portal و Bridge حذف می‌شود. بلوک دامنه مربوط در Caddyfile به‌صورت خودکار حذف نمی‌شود و باید جداگانه بررسی شود.", QMessageBox.Yes | QMessageBox.No)
        if answer != QMessageBox.Yes:
            return
        self.profiles.pop(index)
        self.persist_profiles()
        self.refresh_profile_selector()
        self.new_profile()

    def read_windows_profiles(self):
        if not WINDOWS_CONFIG.is_file():
            QMessageBox.information(
                self, "کانفیگ ویندوز پیدا نشد",
                f"فایل فعلی Bridge در این مسیر وجود ندارد:\n{WINDOWS_CONFIG}\n\nاگر این لپ‌تاپ تازه است، ابتدا Deploy انجام نشده و هنوز کانفیگی برای خواندن وجود ندارد."
            )
            return
        try:
            data = json.loads(WINDOWS_CONFIG.read_text(encoding="utf-8"))
        except Exception as error:
            QMessageBox.critical(self, "خطای JSON", f"خواندن کانفیگ ویندوز ناموفق بود:\n{error}")
            return

        outbound_by_tag = {
            item.get("tag"): item for item in data.get("outbounds", [])
            if isinstance(item, dict) and item.get("tag")
        }
        routing_rules = data.get("routing", {}).get("rules", [])
        existing_by_uuid = {str(item.get("uuid")): item for item in self.profiles}
        portal_ports = {}
        portal_text = self.remote_files.get(REMOTE_CONFIG)
        if portal_text:
            try:
                portal = json.loads(portal_text)
                for inbound in portal.get("inbounds", []):
                    tag = str(inbound.get("tag", ""))
                    match = re.fullmatch(r"office-entry-(.+)", tag)
                    if match and inbound.get("port"):
                        portal_ports[match.group(1)] = int(inbound["port"])
            except Exception:
                pass

        imported = []
        for outbound in data.get("outbounds", []):
            if not isinstance(outbound, dict) or outbound.get("protocol") != "vless":
                continue
            settings = outbound.get("settings", {})
            reverse = settings.get("reverse", {}) if isinstance(settings, dict) else {}
            reverse_tag = str(reverse.get("tag", "")) if isinstance(reverse, dict) else ""
            if not reverse_tag:
                continue
            route = next((
                rule for rule in routing_rules
                if isinstance(rule, dict) and reverse_tag in (rule.get("inboundTag") or [])
            ), None)
            if not route:
                continue
            destination = outbound_by_tag.get(route.get("outboundTag"), {})
            redirect = destination.get("settings", {}).get("redirect", "")
            if not isinstance(redirect, str) or ":" not in redirect:
                continue
            target_host, target_port_text = redirect.rsplit(":", 1)
            try:
                target_port = int(target_port_text)
                profile_uuid = str(uuid.UUID(str(settings.get("id", ""))))
            except (ValueError, TypeError):
                continue

            profile_match = re.fullmatch(r"office-reverse-in-(.+)", reverse_tag)
            profile_id = profile_match.group(1) if profile_match else "crm"
            old = existing_by_uuid.get(profile_uuid, {})
            local_port = int(old.get("local_port") or portal_ports.get(profile_id) or self.local_port.value())
            used_ports = {int(item.get("local_port", 0)) for item in imported}
            if local_port in used_ports:
                local_port = next((candidate for candidate in range(18081, 18150) if candidate not in used_ports), local_port)
            imported.append({
                "id": str(old.get("id") or profile_id),
                "name": str(old.get("name") or profile_id.upper()),
                "domain": str(old.get("domain", "")),
                "target_host": target_host,
                "target_port": target_port,
                "local_port": local_port,
                "uuid": profile_uuid,
                "notes": str(old.get("notes", "")),
                "enabled": bool(old.get("enabled", True))
            })

        if not imported:
            QMessageBox.warning(
                self, "پروفایلی استخراج نشد",
                "کانفیگ ویندوز خوانده شد، اما هیچ مسیر Reverse قابل تشخیص پیدا نشد. ساختار فایل ممکن است با الگوی فعلی متفاوت باشد."
            )
            return
        self.profiles = imported
        self.persist_profiles()
        self.refresh_profile_selector()
        self.profile_selector.setCurrentIndex(0)
        QMessageBox.information(
            self, "پروفایل‌ها خوانده شدند",
            f"{len(imported)} پروفایل از کانفیگ فعلی ویندوز استخراج شد. پورت‌های محلی از portal.json خوانده شدند، اگر قبلاً از VPS دریافت شده باشد؛ در غیر این صورت مقدار محلی فعلی حفظ/پیشنهاد شده است."
        )

    def generate_caddy_from_profiles(self):
        """Generate conservative Caddy site blocks; Caddy obtains and renews public TLS automatically."""
        sites = []
        for profile in self.profiles:
            if not profile.get("enabled", True) or not str(profile.get("domain") or "").strip():
                continue
            domain = str(profile["domain"]).strip()
            if not re.fullmatch(r"[A-Za-z0-9*.-]+(?::\d+)?", domain):
                QMessageBox.warning(self, "دامنه نامعتبر", f"دامنه پروفایل «{profile.get('name')}» معتبر نیست.")
                return
            port = int(profile.get("local_port", 0))
            if not 1 <= port <= 65535:
                QMessageBox.warning(self, "پورت نامعتبر", f"پورت Portal برای «{profile.get('name')}» معتبر نیست.")
                return
            sites.append(f"{domain} {{\n    encode zstd gzip\n    reverse_proxy 127.0.0.1:{port}\n}}")
        if not sites:
            QMessageBox.information(self, "پروفایل دامنه‌دار", "هیچ پروفایل فعال دارای دامنه عمومی نیست.")
            return
        generated = "\n\n".join(sites) + "\n"
        current = self.caddy_editor.toPlainText().rstrip()
        for profile in self.profiles:
            domain = str(profile.get("domain") or "").strip()
            if profile.get("enabled", True) and domain and re.search(rf"(?m)^\s*{re.escape(domain)}\s*\{{", current):
                QMessageBox.warning(self, "دامنه تکراری", f"دامنه {domain} از قبل در Caddyfile وجود دارد. ابتدا بلوک موجود را بررسی/ویرایش کن.")
                return
        self.caddy_editor.setPlainText((current + "\n\n" if current else "") + generated)
        self.append_log("Caddyfile پیشنهادی ساخته شد. قبل از ذخیره، دامنه‌ها و پورت‌ها را بازبینی کن.")
        self.append_log("Caddy برای دامنه عمومی، پس از دسترسی DNS و پورت‌های ACME، گواهی TLS را خودکار صادر و تمدید می‌کند.")
        QMessageBox.information(self, "Caddyfile آماده", "بلوک‌های Reverse Proxy ساخته شدند. اکنون از دکمه «اعتبارسنجی، ذخیره و Reload Caddy» استفاده کن. صدور TLS خودکار Caddy به DNS صحیح و دسترسی ACME از اینترنت نیاز دارد.")

    def sync_profile_domains_from_caddy(self):
        changed = False
        for block in self.caddy_site_blocks:
            match = re.search(r":(\d+)$", block.get("proxy", ""))
            if not match:
                continue
            try:
                local_port = int(match.group(1))
            except ValueError:
                continue
            for profile in self.profiles:
                if int(profile.get("local_port", 0)) == local_port and profile.get("domain") != block.get("header"):
                    profile["domain"] = block.get("header")
                    changed = True
        if changed:
            self.persist_profiles()
            self.refresh_profile_selector()
            if self.profile_selector.count():
                self.load_selected_profile(self.profile_selector.currentIndex())

    def inspect_caddy(self):
        self.start_worker("inspect_caddy")

    def save_caddy(self):
        if not self.caddy_remote_path:
            QMessageBox.warning(self, "Caddyfile", "ابتدا Caddyfile را از VPS بخوان.")
            return
        answer = QMessageBox.question(
            self, "ذخیره Caddyfile",
            "فایل Caddyfile روی VPS اعتبارسنجی و جایگزین می‌شود. قبل از Reload نسخه پشتیبان ساخته خواهد شد. ادامه می‌دهی؟",
            QMessageBox.Yes | QMessageBox.No
        )
        if answer == QMessageBox.Yes:
            self.start_worker("save_caddy", remote_content=self.caddy_editor.toPlainText())

    def _parse_caddy_sites(self):
        content = self.caddy_editor.toPlainText()
        blocks = []
        pattern = re.compile(r"(?ms)^([^\s{}#][^\n{]*)\s*\{\n(.*?)^\}")
        for match in pattern.finditer(content):
            header = match.group(1).strip()
            body = match.group(2)
            proxy = re.search(r"(?m)^\s*reverse_proxy\s+([^\s#]+)", body)
            if proxy:
                blocks.append({"header": header, "proxy": proxy.group(1), "start": match.start(), "end": match.end(), "body": body})
        self.caddy_site_blocks = blocks
        self.caddy_site_selector.blockSignals(True)
        self.caddy_site_selector.clear()
        for block in blocks:
            self.caddy_site_selector.addItem(block["header"], block["header"])
        self.caddy_site_selector.blockSignals(False)
        if blocks:
            self.caddy_site_selector.setCurrentIndex(0)
            self.load_caddy_site_fields(0)

    def load_caddy_site_fields(self, index):
        if index < 0 or index >= len(self.caddy_site_blocks):
            return
        block = self.caddy_site_blocks[index]
        self.caddy_domain_edit.setText(block["header"])
        self.caddy_proxy_edit.setText(block["proxy"])

    def use_profile_for_caddy(self):
        index = self.profile_selector.currentIndex()
        if index < 0 or index >= len(self.profiles):
            QMessageBox.information(self, "پروفایل", "ابتدا یک پروفایل را انتخاب کن.")
            return
        profile = self.profiles[index]
        domain = str(profile.get("domain", "")).strip()
        if not domain:
            QMessageBox.warning(self, "دامنه پروفایل", "برای این پروفایل دامنه عمومی تعریف نشده است.")
            return
        self.caddy_domain_edit.setText(domain)
        self.caddy_proxy_edit.setText(f"127.0.0.1:{int(profile.get('local_port', 0))}")
        match_index = next((i for i, block in enumerate(self.caddy_site_blocks) if block.get("header") == domain), -1)
        self.caddy_site_selector.setCurrentIndex(match_index)

    def new_caddy_site(self):
        self.caddy_site_selector.setCurrentIndex(-1)
        self.caddy_domain_edit.clear()
        self.caddy_proxy_edit.clear()

    def apply_caddy_site_fields(self):
        domain = self.caddy_domain_edit.text().strip()
        proxy = self.caddy_proxy_edit.text().strip()
        domain_ok = bool(re.fullmatch(r"[A-Za-z0-9*.-]+(?::\d+)?", domain))
        proxy_ok = bool(re.fullmatch(r"(?:https?://)?[A-Za-z0-9.-]+:\d+", proxy))
        if not domain_ok or not proxy_ok:
            QMessageBox.warning(self, "مقادیر نامعتبر", "دامنه و مقصد باید به‌شکل hostname[:port] و host:port باشند. برای ساختارهای پیشرفته از ویرایشگر خام استفاده کن.")
            return
        content = self.caddy_editor.toPlainText()
        index = self.caddy_site_selector.currentIndex()
        if 0 <= index < len(self.caddy_site_blocks):
            block = self.caddy_site_blocks[index]
            body = block["body"]
            if re.search(r"(?m)^\s*reverse_proxy\s+[^\s#]+", body):
                body = re.sub(r"(?m)^(\s*reverse_proxy\s+)[^\s#]+", lambda m: m.group(1) + proxy, body, count=1)
            else:
                body = body.rstrip() + "\n    reverse_proxy " + proxy + "\n"
            replacement = domain + " {\n" + body.rstrip("\n") + "\n}"
            content = content[:block["start"]] + replacement + content[block["end"]:]
        else:
            if re.search(r"(?m)^" + re.escape(domain) + r"\s*\{", content):
                QMessageBox.warning(self, "دامنه تکراری", "برای این دامنه بلوک موجود پیدا شد؛ آن را از فهرست انتخاب کن.")
                return
            addition = ("\n\n" if content.strip() else "") + domain + " {\n    reverse_proxy " + proxy + "\n}\n"
            content = content.rstrip() + addition
        self.caddy_editor.setPlainText(content)
        self._parse_caddy_sites()
        self.sync_profile_domains_from_caddy()
        self.append_log(f"تغییر دامنه {domain} فقط در ویرایشگر محلی اعمال شد؛ هنوز روی VPS ذخیره نشده است.")

    def values(self):
        return {
            "host": self.host.text().strip(),
            "ssh_port": self.ssh_port.value(),
            "username": self.username.text().strip(),
            "auth_mode": self.auth_mode.currentData(),
            "password": self.password.text(),
            "ssh_key": self.ssh_key.text().strip(),

            "uuid": self.uuid_edit.text().strip(),

            "public_port": self.public_port.value(),
            "local_port": self.local_port.value(),

            "crm_ip": self.crm_ip.text().strip(),
            "crm_port": self.crm_port.value(),

            "cert_path": self.cert_path.text().strip(),
            "cert_key_path": self.cert_key_path.text().strip(),

            "xray_path": self.xray_path.text().strip(),
            "offline_xray_package": self.offline_package_path.text().strip() if hasattr(self, "offline_package_path") else "",
            "offline_xray_sha256": self.offline_sha256.text().strip() if hasattr(self, "offline_sha256") else "",
            "allow_online_xray": not (hasattr(self, "offline_only_checkbox") and self.offline_only_checkbox.isChecked()),
            "profiles": [dict(item) for item in self.profiles],
            "tls_server_name": self.host.text().strip(),
            "remote_xray_path": getattr(self, "remote_xray_path", REMOTE_XRAY),
            "remote_xray_version": getattr(self, "remote_xray_version", ""),
            "install_caddy": bool(getattr(self, "wizard_caddy_checkbox", None) and self.wizard_caddy_checkbox.isChecked())
        }

    def append_log(self, message):
        self.output.append(message)

    def append_wizard_log(self, message):
        if self.active_mode in (
            "windows_discover", "windows_install_xray",
            "setup_discover", "vps_install_prerequisites", "firewall_apply", "deploy"
        ) and hasattr(self, "wizard_report"):
            self.wizard_report.append(message)

    def set_busy(self, busy):
        self.deploy_button.setEnabled(not busy)
        self.test_button.setEnabled(not busy)
        self.setup_wizard_button.setEnabled(not busy)
        for name in ("wizard_check_button", "wizard_install_button", "wizard_deploy_button", "wizard_firewall_button"):
            control = getattr(self, name, None)
            if control is not None:
                control.setEnabled(not busy)
        self.inspect_button.setEnabled(not busy)
        self.remote_status_button.setEnabled(not busy)
        self.restore_snapshot_button.setEnabled(
            self.remote_data_loaded and self.snapshot_selector.count() > 0 and not busy
        )
        remote_ready = self.remote_data_loaded and not busy
        self.remote_save_button.setEnabled(remote_ready)
        self.remote_delete_button.setEnabled(remote_ready)
        self.remote_remove_all_button.setEnabled(remote_ready)
        for button in getattr(self, "profile_buttons", []):
            button.setEnabled(not busy)
        for button_name in ("caddy_read_button", "caddy_save_button", "caddy_site_apply_button", "caddy_new_site_button", "caddy_profile_button", "caddy_generate_button"):
            button = getattr(self, button_name, None)
            if button is not None:
                if button_name == "caddy_save_button":
                    button.setEnabled(bool(self.caddy_remote_path) and not busy)
                else:
                    button.setEnabled(not busy)

    def confirm_ssh_host_key(self, message):
        """Ask the user to verify and explicitly trust a first-seen SSH host key."""
        box = QMessageBox(self)
        box.setIcon(QMessageBox.Warning)
        box.setWindowTitle("تأیید هویت سرور SSH")
        box.setText("کلید هویت این سرور قبلاً در این برنامه ثبت نشده است.")
        box.setInformativeText(
            "اثر انگشت زیر را از پنل ارائه‌دهنده VPS یا یک مسیر مستقل بررسی کن. "
            "اگر اثر انگشت را تأیید نکرده‌ای، گزینه خیر را انتخاب کن."
        )
        box.setDetailedText(str(message))
        box.setStandardButtons(QMessageBox.Yes | QMessageBox.No)
        box.setDefaultButton(QMessageBox.No)
        box.button(QMessageBox.Yes).setText("اثر انگشت را بررسی کردم؛ اعتماد کن")
        box.button(QMessageBox.No).setText("اعتماد نکن")
        approved = box.exec() == QMessageBox.Yes

        worker = self.worker
        if worker is not None and worker.isRunning():
            worker.approve_host_key(approved)

    def start_worker(self, mode, remote_path=None, remote_content=None):
        self.output.clear()
        self.set_busy(True)
        self.active_mode = mode

        self.worker = DeploymentWorker(
            self.values(),
            mode,
            remote_path=remote_path,
            remote_content=remote_content
        )

        self.worker.log.connect(self.append_log)
        self.worker.log.connect(self.append_wizard_log)
        self.worker.success.connect(self.on_success)
        self.worker.failure.connect(self.on_failure)
        self.worker.data_ready.connect(self.on_remote_data)
        self.worker.host_key_request.connect(self.confirm_ssh_host_key)

        self.worker.start()

    def start_setup_wizard(self):
        self.open_setup_wizard()


    def handle_setup_discovery(self, info):
        listeners = info.get("listeners", "")
        occupied = set()
        for match in re.finditer(r":(\d+)\s", listeners):
            try:
                occupied.add(int(match.group(1)))
            except ValueError:
                pass

        def choose_port(candidates):
            return next((port for port in candidates if port not in occupied), candidates[0])

        fresh = bool(info.get("is_fresh_candidate"))
        project_exists = bool(info.get("has_project"))
        summary = [
            f"سیستم‌عامل: {info.get('os_name', 'نامشخص')}",
            f"معماری: {info.get('architecture') or 'نامشخص'}",
            f"دسترسی root: {'بله' if info.get('is_root') else 'خیر'}",
            f"Xray: {info.get('xray_path') or 'پیدا نشد'} ({info.get('xray_version') or 'نسخه نامشخص'})",
            f"Caddy: {info.get('caddy_path') or 'پیدا نشد'}",
            f"سرویس Caddy: {info.get('caddy_service') or 'نامشخص'}",
            f"ابزارهای فایروال: {info.get('firewall_tools') or 'شناسایی نشد'}",
            f"گواهی فعلی قابل‌خواندن: {info.get('cert_file_readable', 'نامشخص')}",
            f"کلید فعلی قابل‌خواندن: {info.get('cert_key_readable', 'نامشخص')}",
            f"فایل portal.json: {info.get('portal_config')}",
            f"واحد Systemd: {info.get('portal_unit')}",
            "",
        ]

        if project_exists:
            summary.append("نتیجه: پروژه OfficeBridge از قبل روی VPS وجود دارد.")
            summary.append("برای جلوگیری از بازنویسی ناخواسته، مقادیر عملیاتی فرم تغییر داده نشدند.")
        else:
            public_port = choose_port([2443, 2444, 2053, 2083, 8443, 10443])
            local_port = choose_port([18080, 18081, 18082, 18083, 18084])
            if local_port == public_port:
                local_port = choose_port([18081, 18082, 18083, 18084, 18085])

            # These are suggestions only. CRM address remains user-provided because
            # it belongs to the office LAN and cannot be inferred reliably from VPS.
            self.uuid_edit.setText(str(uuid.uuid4()))
            self.public_port.setValue(public_port)
            self.local_port.setValue(local_port)
            if info.get("cert_file_readable") != "yes":
                self.cert_path.setText("/etc/ssl/officebridge/fullchain.pem")
            if info.get("cert_key_readable") != "yes":
                self.cert_key_path.setText("/etc/ssl/officebridge/privkey.pem")

            summary.append("نتیجه: فایل‌های اختصاصی OfficeBridge پیدا نشدند.")
            summary.append("مقادیر پیشنهادی زیر در فرم تولید کانفیگ قرار گرفتند:")
            summary.append(f"UUID جدید: {self.uuid_edit.text()}")
            summary.append(f"پورت عمومی پیشنهادی: {public_port}")
            summary.append(f"پورت داخلی پیشنهادی: {local_port}")
            summary.append(f"مسیر پیشنهادی گواهی: {self.cert_path.text()}")
            summary.append(f"مسیر پیشنهادی کلید: {self.cert_key_path.text()}")
            summary.append("")
            summary.append("IP و پورت CRM باید توسط کاربر و بر اساس شبکه دفتر وارد/تأیید شوند.")
            summary.append("مسیرهای گواهی فقط پیشنهاد هستند؛ فایل گواهی هنوز نصب یا صادر نشده است.")

        if not info.get("is_root"):
            summary.append("")
            summary.append("هشدار: کاربر SSH دسترسی root ندارد؛ عملیات نصب فعلی احتمالاً قابل اجرا نخواهد بود.")

        if not info.get("systemd"):
            summary.append("هشدار: systemd شناسایی نشد؛ این VPS با روش سرویس‌دهی فعلی سازگار نیست یا نیازمند بررسی است.")

        summary.append("")
        summary.append("این مرحله فقط کشف وضعیت و پیشنهاد مقادیر است؛ هیچ نصب یا تغییری روی VPS انجام نشده.")
        if self.wizard_target.currentData() == "both":
            summary.append("برای بررسی سمت ویندوز، مقصد ویزارد را به «کامپیوتر ویندوزی دفتر» تغییر بده و مرحله بررسی را دوباره اجرا کن.")
        rendered = "\n".join(summary)
        self.append_log(rendered)
        self.wizard_report.setPlainText(rendered)
        self.wizard_status.setText("بررسی VPS انجام شد؛ برای نصب پیش‌نیازها مرحله دوم را اجرا کن.")
        QMessageBox.information(self, "نتیجه بررسی VPS", rendered)

    def inspect_remote(self):
        if not self.host.text().strip():
            QMessageBox.warning(self, "خطا", "آدرس VPS را وارد کن.")
            return
        if (
            self.auth_mode.currentData() == "password"
            and not self.password.text()
        ):
            QMessageBox.warning(self, "خطا", "رمز SSH وارد نشده است.")
            return
        self.start_worker("inspect_remote")

    def on_remote_data(self, payload):
        if "windows_discovery" in payload:
            info = payload["windows_discovery"]
            report = [
                f"سیستم‌عامل: {info.get('os', 'نامشخص')}",
                f"نسخه Windows: {info.get('windows_version', 'نامشخص')}",
                f"معماری: {info.get('machine')} / {info.get('architecture')}",
                f"Administrator: {'بله' if info.get('is_admin') else 'خیر'}",
                f"Xray: {info.get('xray_version')}",
                f"مسیر Xray: {info.get('xray_path') or 'پیدا نشد'}",
                "",
                "این مرحله فقط سیستم را بررسی کرد و تغییری اعمال نکرد.",
            ]
            rendered = "\n".join(report)
            self.wizard_report.setPlainText(rendered)
            self.wizard_status.setText("بررسی ویندوز انجام شد.")
            if info.get("xray_path"):
                self.xray_path.setText(info["xray_path"])
            return
        if "vps_prerequisites" in payload:
            info = payload["vps_prerequisites"]
            self.remote_xray_path = info["xray_path"]
            self.remote_xray_version = info["xray_version"]
            self.wizard_report.append(
                f"\nپیش‌نیازهای VPS آماده شدند.\nXray: {info['xray_version']}\nمسیر: {info['xray_path']}"
            )
            self.wizard_status.setText("پیش‌نیازهای VPS نصب شدند؛ مرحله بعد تکمیل تنظیمات و Deploy است.")
            return
        if "windows_xray_installed" in payload:
            info = payload["windows_xray_installed"]
            self.xray_path.setText(info["path"])
            self.wizard_report.append(f"\nXray نصب شد: {info['path']}\nنسخه: {info['version']}")
            self.wizard_status.setText("Xray ویندوز نصب شد؛ مرحله بعد بررسی VPS و سپس Deploy است.")
            return
        if "setup_discovery" in payload:
            discovered = payload["setup_discovery"]
            if discovered.get("xray_path"):
                self.remote_xray_path = discovered["xray_path"].splitlines()[0].strip()
            if discovered.get("xray_version"):
                self.remote_xray_version = discovered["xray_version"]
            self.handle_setup_discovery(discovered)
            return

        if "caddy_file" in payload:
            info = payload["caddy_file"]
            self.caddy_remote_path = info.get("path")
            self.caddy_path_label.setText("Caddyfile: " + str(self.caddy_remote_path))
            self.caddy_editor.setPlainText(info.get("content", ""))
            self.caddy_save_button.setEnabled(True)
            self._parse_caddy_sites()
            self.sync_profile_domains_from_caddy()
            return

        if "service_report" in payload:
            self.output.append(payload["service_report"])
            return

        self.remote_files = payload.get("files", {})
        backups = payload.get("backups", [])
        self.snapshot_selector.clear()
        for stamp in backups:
            self.snapshot_selector.addItem(stamp, stamp)
        self.restore_snapshot_button.setEnabled(bool(backups))
        active = payload.get("service_active", "unknown")
        enabled = payload.get("service_enabled", "unknown")
        hostname = payload.get("hostname", "unknown")

        self.remote_status_base = (
            f"VPS: {hostname} | سرویس: {active} | فعال‌سازی هنگام بوت: {enabled}"
        )
        self.remote_data_loaded = True
        self.on_remote_file_changed()

    def on_remote_file_changed(self):
        path = self.remote_file.currentData()
        content = self.remote_files.get(path)
        is_json = path == REMOTE_CONFIG
        self.structured_box.setEnabled(is_json and content is not None)
        self.apply_fields_button.setEnabled(is_json and content is not None)
        self.refresh_fields_button.setEnabled(is_json and content is not None)

        if content is None:
            self.remote_editor.clear()
            self.remote_status.setText(
                self.remote_status_base + f" | فایل {path} روی VPS موجود نیست."
            )
            self.inbound_selector.clear()
            self.client_selector.clear()
            self.endpoint_selector.clear()
            return

        self.remote_editor.setPlainText(content)
        self.remote_status.setText(self.remote_status_base)
        if is_json:
            self.load_structured_json(content)
        else:
            self.inbound_selector.clear()
            self.client_selector.clear()
            self.endpoint_selector.clear()

    def load_structured_json(self, content):
        try:
            self.structured_json = json.loads(content)
        except (json.JSONDecodeError, TypeError) as error:
            self.structured_json = None
            self.inbound_selector.clear()
            self.client_selector.clear()
            self.endpoint_selector.clear()
            self.config_diff.setPlainText(f"JSON قابل تجزیه نیست: {error}")
            return

        self.inbound_selector.blockSignals(True)
        self.inbound_selector.clear()
        inbounds = self.structured_json.get("inbounds", [])
        for index, inbound in enumerate(inbounds):
            if not isinstance(inbound, dict):
                continue
            label = (
                f"{index + 1}. {inbound.get('tag', '(بدون tag)')} | "
                f"{inbound.get('protocol', '?')} | "
                f"{inbound.get('listen', '*')}:{inbound.get('port', '?')}"
            )
            self.inbound_selector.addItem(label, index)
        self.inbound_selector.blockSignals(False)

        self.sync_main_deploy_fields_from_json()
        self.populate_json_tree()
        self.rebuild_endpoint_inventory()
        self.populate_structured_fields()

    def sync_main_deploy_fields_from_json(self):
        if not isinstance(self.structured_json, dict):
            return
        inbounds = self.structured_json.get("inbounds", [])
        for inbound in inbounds:
            if not isinstance(inbound, dict):
                continue
            protocol = inbound.get("protocol")
            if protocol == "vless":
                self.public_port.setValue(self._safe_port(inbound.get("port", 2443)))
                settings = inbound.get("settings", {})
                clients = settings.get("clients", []) if isinstance(settings, dict) else []
                if clients and isinstance(clients[0], dict) and clients[0].get("id"):
                    self.uuid_edit.setText(str(clients[0]["id"]))
                stream = inbound.get("streamSettings", {})
                tls = stream.get("tlsSettings", {}) if isinstance(stream, dict) else {}
                certs = tls.get("certificates", []) if isinstance(tls, dict) else []
                if certs and isinstance(certs[0], dict):
                    if certs[0].get("certificateFile"):
                        self.cert_path.setText(str(certs[0]["certificateFile"]))
                    if certs[0].get("keyFile"):
                        self.cert_key_path.setText(str(certs[0]["keyFile"]))
            elif protocol == "tunnel":
                self.local_port.setValue(self._safe_port(inbound.get("port", 18080)))

    def populate_json_tree(self):
        self.json_tree.clear()
        if self.structured_json is None:
            return

        def add_node(parent, key, value):
            if isinstance(value, dict):
                item = QTreeWidgetItem([str(key), "{...}"])
                parent.addChild(item)
                for child_key, child_value in value.items():
                    add_node(item, child_key, child_value)
            elif isinstance(value, list):
                item = QTreeWidgetItem([str(key), f"[{len(value)} items]"])
                parent.addChild(item)
                for index, child_value in enumerate(value):
                    add_node(item, f"[{index}]", child_value)
            else:
                item = QTreeWidgetItem([str(key), str(value)])
                parent.addChild(item)

        root = self.json_tree.invisibleRootItem()
        add_node(root, "portal.json", self.structured_json)
        self.json_tree.expandToDepth(1)

    def rebuild_endpoint_inventory(self):
        self.endpoint_selector.blockSignals(True)
        self.endpoint_selector.clear()
        self.endpoint_records = []

        def walk(node, path="$"):
            if isinstance(node, dict):
                address_keys = ("listen", "address", "serverName", "server_name", "redirect", "ip")
                address = next((node.get(k) for k in address_keys if isinstance(node.get(k), (str, int))), None)
                port = node.get("port")
                if address is not None or port is not None:
                    record = {
                        "path": path,
                        "address": str(address) if address is not None else "",
                        "port": str(port) if port is not None else "",
                    }
                    if record["address"] or record["port"]:
                        self.endpoint_records.append(record)
                        label = f"{path}  |  {record['address'] or 'بدون IP'}:{record['port'] or 'بدون پورت'}"
                        self.endpoint_selector.addItem(label, len(self.endpoint_records) - 1)
                for key, value in node.items():
                    walk(value, f"{path}.{key}")
            elif isinstance(node, list):
                for idx, value in enumerate(node):
                    walk(value, f"{path}[{idx}]")

        walk(self.structured_json)
        self.endpoint_selector.blockSignals(False)

    def on_endpoint_selected(self):
        index = self.endpoint_selector.currentData()
        if index is None or not hasattr(self, "endpoint_records"):
            return
        record = self.endpoint_records[index]
        match = re.match(r"^\$\.inbounds\[(\d+)\]", record["path"])
        if match:
            inbound_index = int(match.group(1))
            combo_index = self.inbound_selector.findData(inbound_index)
            if combo_index >= 0:
                self.inbound_selector.setCurrentIndex(combo_index)
                self.remote_status.setText(
                    self.remote_status_base + f" | تنظیم انتخاب‌شده: {record['path']}"
                )
                return

        # Other address/port pairs (for example outbound endpoints) are surfaced
        # in the same fields for inspection, but cannot accidentally overwrite an inbound.
        self.field_listen.setText(record["address"])
        if record["port"].isdigit() and 1 <= int(record["port"]) <= 65535:
            self.field_port.setValue(int(record["port"]))
        self.apply_fields_button.setEnabled(False)
        self.remote_status.setText(
            self.remote_status_base + f" | Endpoint فقط جهت مشاهده: {record['path']} "
            "(برای ویرایش ساختاری، یک Inbound انتخاب کن.)"
        )

    def reload_structured_from_editor(self):
        self.load_structured_json(self.remote_editor.toPlainText())

    def populate_structured_fields(self, *_):
        if not isinstance(getattr(self, "structured_json", None), dict):
            return
        inbound_index = self.inbound_selector.currentData()
        inbounds = self.structured_json.get("inbounds", [])
        if inbound_index is None or inbound_index >= len(inbounds):
            return
        inbound = inbounds[inbound_index]
        if not isinstance(inbound, dict):
            return
        self.apply_fields_button.setEnabled(True)

        self.client_selector.blockSignals(True)
        previous_client = self.client_selector.currentData()
        self.client_selector.clear()
        clients = (
            inbound.get("settings", {}).get("clients", [])
            if isinstance(inbound.get("settings"), dict) else []
        )
        for index, client in enumerate(clients):
            if isinstance(client, dict):
                client_id = client.get("id", "(بدون UUID)")
                self.client_selector.addItem(f"{index + 1}. {client_id}", index)
        if previous_client is not None and previous_client < self.client_selector.count():
            self.client_selector.setCurrentIndex(previous_client)
        self.client_selector.blockSignals(False)

        self.field_tag.setText(str(inbound.get("tag", "")))
        self.field_listen.setText(str(inbound.get("listen", "")))
        self.field_port.setValue(self._safe_port(inbound.get("port", 1)))
        self.field_protocol.setText(str(inbound.get("protocol", "")))

        # Synchronize matching values into the main deployment form.
        if inbound.get("protocol") == "vless":
            self.public_port.setValue(self._safe_port(inbound.get("port", 2443)))
        elif inbound.get("protocol") == "tunnel":
            self.local_port.setValue(self._safe_port(inbound.get("port", 18080)))

        stream = inbound.get("streamSettings", {})
        stream = stream if isinstance(stream, dict) else {}
        self.field_network.setText(str(stream.get("network", "")))
        self.field_security.setText(str(stream.get("security", "")))

        tls = stream.get("tlsSettings", {})
        tls = tls if isinstance(tls, dict) else {}
        self.field_server_name.setText(str(tls.get("serverName", "")))
        certs = tls.get("certificates", [])
        cert = certs[0] if certs and isinstance(certs[0], dict) else {}
        self.field_cert_path.setText(str(cert.get("certificateFile", "")))
        self.field_key_path.setText(str(cert.get("keyFile", "")))
        if cert.get("certificateFile"):
            self.cert_path.setText(str(cert.get("certificateFile")))
        if cert.get("keyFile"):
            self.cert_key_path.setText(str(cert.get("keyFile")))

        client_index = self.client_selector.currentData()
        client = clients[client_index] if client_index is not None and client_index < len(clients) else {}
        if not isinstance(client, dict):
            client = {}
        self.field_uuid.setText(str(client.get("id", "")))
        if client.get("id"):
            self.uuid_edit.setText(str(client.get("id")))
        reverse = client.get("reverse", {})
        self.field_reverse_tag.setText(
            str(reverse.get("tag", "")) if isinstance(reverse, dict) else ""
        )

    @staticmethod
    def _safe_port(value):
        try:
            port = int(value)
            return port if 1 <= port <= 65535 else 1
        except (TypeError, ValueError):
            return 1

    def compare_with_deploy_config(self):
        try:
            current_obj = json.loads(self.remote_editor.toPlainText())
            generated_obj = json.loads(make_portal_config(self.values()))
            current_lines = json.dumps(
                current_obj, indent=2, ensure_ascii=False
            ).splitlines()
            generated_lines = json.dumps(
                generated_obj, indent=2, ensure_ascii=False
            ).splitlines()
            diff = list(difflib.unified_diff(
                current_lines,
                generated_lines,
                fromfile="VPS فعلی",
                tofile="خروجی فرم Deploy",
                lineterm=""
            ))
            self.config_diff.setPlainText(
                "\n".join(diff) if diff else
                "تنظیمات فعلی VPS با خروجی فعلی فرم Deploy یکسان است."
            )
        except Exception as error:
            self.config_diff.setPlainText(f"مقایسه انجام نشد: {error}")

    def apply_structured_fields(self):
        if not isinstance(getattr(self, "structured_json", None), dict):
            return
        inbound_index = self.inbound_selector.currentData()
        if inbound_index is None:
            return

        before = json.dumps(self.structured_json, indent=2, ensure_ascii=False).splitlines()
        inbound = self.structured_json["inbounds"][inbound_index]
        inbound["tag"] = self.field_tag.text().strip()
        inbound["listen"] = self.field_listen.text().strip()
        inbound["port"] = self.field_port.value()
        inbound["protocol"] = self.field_protocol.text().strip()

        stream = inbound.get("streamSettings")
        has_stream_values = any((
            self.field_network.text().strip(),
            self.field_security.text().strip(),
            self.field_server_name.text().strip(),
            self.field_cert_path.text().strip(),
            self.field_key_path.text().strip(),
        ))
        if isinstance(stream, dict) or has_stream_values:
            if not isinstance(stream, dict):
                stream = {}
                inbound["streamSettings"] = stream
            if self.field_network.text().strip():
                stream["network"] = self.field_network.text().strip()
            else:
                stream.pop("network", None)
            if self.field_security.text().strip():
                stream["security"] = self.field_security.text().strip()
            else:
                stream.pop("security", None)

            tls = stream.get("tlsSettings")
            has_tls_values = any((
                self.field_server_name.text().strip(),
                self.field_cert_path.text().strip(),
                self.field_key_path.text().strip(),
            ))
            if isinstance(tls, dict) or has_tls_values:
                if not isinstance(tls, dict):
                    tls = {}
                    stream["tlsSettings"] = tls
                if self.field_server_name.text().strip():
                    tls["serverName"] = self.field_server_name.text().strip()
                else:
                    tls.pop("serverName", None)

                certs = tls.get("certificates")
                if not isinstance(certs, list):
                    certs = []
                    tls["certificates"] = certs
                if not certs:
                    certs.append({})
                if not isinstance(certs[0], dict):
                    certs[0] = {}
                if self.field_cert_path.text().strip():
                    certs[0]["certificateFile"] = self.field_cert_path.text().strip()
                else:
                    certs[0].pop("certificateFile", None)
                if self.field_key_path.text().strip():
                    certs[0]["keyFile"] = self.field_key_path.text().strip()
                else:
                    certs[0].pop("keyFile", None)

        client_index = self.client_selector.currentData()
        if client_index is not None:
            settings = inbound.setdefault("settings", {})
            if not isinstance(settings, dict):
                settings = {}
                inbound["settings"] = settings
            clients = settings.setdefault("clients", [])
            while len(clients) <= client_index:
                clients.append({})
            client = clients[client_index]
            if not isinstance(client, dict):
                client = {}
                clients[client_index] = client
            client["id"] = self.field_uuid.text().strip()
            reverse = client.get("reverse")
            if isinstance(reverse, dict) or self.field_reverse_tag.text().strip():
                if not isinstance(reverse, dict):
                    reverse = {}
                    client["reverse"] = reverse
                if self.field_reverse_tag.text().strip():
                    reverse["tag"] = self.field_reverse_tag.text().strip()
                else:
                    reverse.pop("tag", None)

        rendered = json.dumps(self.structured_json, indent=2, ensure_ascii=False)
        self.remote_editor.setPlainText(rendered)
        after = rendered.splitlines()
        diff = list(difflib.unified_diff(
            before, after, fromfile="قبل", tofile="بعد", lineterm=""
        ))
        self.config_diff.setPlainText("\n".join(diff) if diff else "تغییری اعمال نشده است.")
        self.populate_json_tree()
        self.rebuild_endpoint_inventory()
        self.populate_structured_fields()


    def save_remote_file(self):
        path = self.remote_file.currentData()
        if path not in (REMOTE_CONFIG, REMOTE_UNIT):
            return
        answer = QMessageBox.question(
            self,
            "تأیید ذخیره",
            f"فایل زیر پس از اعتبارسنجی جایگزین می‌شود؟\n\n{path}\n\n"
            "نسخه قبلی، در صورت وجود، در پوشه پشتیبان VPS نگهداری می‌شود. "
            "اگر سرویس در حال اجرا باشد پس از ذخیره Restart می‌شود.",
            QMessageBox.Yes | QMessageBox.No
        )
        if answer == QMessageBox.Yes:
            self.start_worker(
                "save_remote_file",
                remote_path=path,
                remote_content=self.remote_editor.toPlainText()
            )

    def delete_remote_file(self):
        path = self.remote_file.currentData()
        answer = QMessageBox.warning(
            self,
            "حذف فایل اختصاصی",
            f"فقط فایل زیر حذف می‌شود؟\n\n{path}\n\n"
            "سرویس اختصاصی xray-office-portal نیز Stop و Disable می‌شود "
            "تا پس از حذف فایل دوباره اجرا نشود. نسخه پشتیبان نگهداری می‌شود.",
            QMessageBox.Yes | QMessageBox.No
        )
        if answer == QMessageBox.Yes:
            self.start_worker("delete_remote_file", remote_path=path)

    def remove_remote_project(self):
        answer = QMessageBox.warning(
            self,
            "حذف کامل OfficeBridge از VPS",
            "این عملیات سرویس اختصاصی xray-office-portal را Stop و Disable می‌کند "
            "و فقط این دو فایل را حذف می‌کند:\n\n"
            f"{REMOTE_CONFIG}\n{REMOTE_UNIT}\n\n"
            "فایل‌های موجود ابتدا در /root/officebridge-backups پشتیبان‌گیری می‌شوند.\n"
            "هیچ فایل دیگری از X-UI، سنایی، Caddy یا تنظیمات شبکه حذف نمی‌شود.\n\n"
            "آیا مطمئنی؟",
            QMessageBox.Yes | QMessageBox.No
        )
        if answer == QMessageBox.Yes:
            self.start_worker("remove_remote_project")

    def restore_remote_snapshot(self):
        stamp = self.snapshot_selector.currentData()
        if not stamp:
            QMessageBox.information(self, "Snapshot", "نسخه پشتیبانی برای بازیابی وجود ندارد.")
            return
        answer = QMessageBox.warning(
            self,
            "تأیید بازیابی Snapshot",
            f"تنظیمات موجود VPS با نسخه پشتیبان زیر جایگزین می‌شود؟\n\n{stamp}\n\n"
            "قبل از بازیابی، وضعیت فعلی نیز در یک Snapshot جداگانه ذخیره می‌شود.\n"
            "در صورت شکست Restart، تلاش برای بازگردانی وضعیت قبلی انجام می‌شود.",
            QMessageBox.Yes | QMessageBox.No
        )
        if answer == QMessageBox.Yes:
            self.start_worker("restore_remote_snapshot", remote_path=stamp)

    def inspect_remote_service(self):
        if not self.host.text().strip():
            QMessageBox.warning(self, "خطا", "آدرس VPS را وارد کن.")
            return
        if self.auth_mode.currentData() == "password" and not self.password.text():
            QMessageBox.warning(self, "خطا", "رمز SSH وارد نشده است.")
            return
        self.start_worker("inspect_remote_service")

    def test_ssh(self):
        if not self.host.text().strip():
            QMessageBox.warning(
                self, "خطا", "آدرس VPS را وارد کن."
            )
            return

        self.start_worker("ssh")

    def start_deployment(self):
        if not is_windows_admin():
            QMessageBox.warning(
                self,
                "دسترسی Administrator",
                "برنامه را با Run as administrator اجرا کن."
            )
            return

        if not self.host.text().strip():
            QMessageBox.warning(
                self, "خطا", "آدرس VPS را وارد کن."
            )
            return

        if (
            self.auth_mode.currentData() == "password"
            and not self.password.text()
        ):
            QMessageBox.warning(
                self, "خطا", "رمز SSH وارد نشده است."
            )
            return

        answer = QMessageBox.question(
            self,
            "تأیید عملیات",
            "برنامه تنظیمات اختصاصی OfficeBridge را در ویندوز و VPS "
            "ایجاد یا به‌روزرسانی می‌کند.\n\n"
            "فایل‌های قبلی OfficeBridge پشتیبان‌گیری می‌شوند.\n"
            "آیا ادامه می‌دهی؟",
            QMessageBox.Yes | QMessageBox.No
        )

        if answer != QMessageBox.Yes:
            return

        self.start_worker("deploy")

    def on_success(self, message):
        self.append_log("SUCCESS: " + message)
        if self.active_mode in ("windows_install_xray", "vps_install_prerequisites"):
            self.wizard_report.append("\nموفق: " + message)
            self.wizard_status.setText(message)
        if self.active_mode in (
            "save_remote_file", "delete_remote_file", "remove_remote_project",
            "restore_remote_snapshot"
        ):
            self.remote_data_loaded = False
            self.remote_status_base = (
                "اطلاعات قبلی است؛ برای مشاهده وضعیت جدید دوباره از VPS بخوان."
            )
            self.remote_status.setText(self.remote_status_base)
        self.set_busy(False)

        QMessageBox.information(
            self,
            "عملیات موفق",
            message
        )

    def on_failure(self, message):
        self.append_log("ERROR: " + message)
        if hasattr(self, "wizard_report"):
            self.wizard_report.append("\nخطا: " + message)
            self.wizard_status.setText("عملیات ناموفق بود؛ جزئیات در گزارش آمده است.")
        self.set_busy(False)

        QMessageBox.critical(
            self,
            "خطا",
            message
        )


# ============================================================
# Entry point
# ============================================================

def main():
    app = QApplication(sys.argv)

    window = MainWindow()
    window.show()

    sys.exit(app.exec())


if __name__ == "__main__":
    try:
        main()
    except Exception as startup_error:
        message = (
            "OfficeBridge Manager نتوانست اجرا شود.\n\n"
            f"{startup_error}"
        )
        print(message, file=sys.stderr)
        try:
            if os.name == "nt":
                ctypes.windll.user32.MessageBoxW(
                    None, message, APP_NAME, 0x10
                )
        except Exception:
            pass
        raise
