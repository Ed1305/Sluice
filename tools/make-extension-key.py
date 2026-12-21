"""
Generates the extension's signing key and derives its permanent extension ID.

Why this exists: an unpacked Chrome extension normally gets an ID derived from the folder
it was loaded from, so it changes on every machine -- which is why installers for this kind
of tool usually make you copy an ID and paste it into a config file.

Putting the PUBLIC key in manifest.json pins the ID forever, on every machine, packed or
unpacked. The native-messaging manifest can then name it up front and the whole paste-the-ID
step disappears.

    python3 tools/make-extension-key.py            # reuse the existing key if there is one
    python3 tools/make-extension-key.py --force    # make a new one (CHANGES THE ID)

The private key is written to keys/extension-private.pem and is NOT committed: it is only
needed to publish a packed .crx under the same ID.
"""
import argparse
import base64
import hashlib
import json
import pathlib
import sys

from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import rsa

ROOT = pathlib.Path(__file__).resolve().parent.parent
KEY_DIR = ROOT / "keys"
PRIVATE_KEY = KEY_DIR / "extension-private.pem"
MANIFEST = ROOT / "src" / "Sluice.Extension" / "manifest.json"
HOST_MANIFEST = ROOT / "src" / "Sluice.Extension" / "com.sluice.bridge.json"


def extension_id(public_der: bytes) -> str:
    """Chrome's rule: first 128 bits of SHA-256 over the DER public key, hex mapped a-p."""
    digest = hashlib.sha256(public_der).hexdigest()[:32]
    return "".join(chr(ord("a") + int(c, 16)) for c in digest)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--force", action="store_true", help="generate a new key")
    args = parser.parse_args()

    KEY_DIR.mkdir(exist_ok=True)

    if PRIVATE_KEY.exists() and not args.force:
        key = serialization.load_pem_private_key(PRIVATE_KEY.read_bytes(), password=None)
        print(f"reusing {PRIVATE_KEY.relative_to(ROOT)}")
    else:
        if PRIVATE_KEY.exists():
            print("WARNING: replacing the key changes the extension ID. Anyone who already "
                  "installed the extension will have to reconnect it.", file=sys.stderr)
        key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
        PRIVATE_KEY.write_bytes(key.private_bytes(
            encoding=serialization.Encoding.PEM,
            format=serialization.PrivateFormat.PKCS8,
            encryption_algorithm=serialization.NoEncryption()))
        try:
            PRIVATE_KEY.chmod(0o600)
        except OSError:
            pass
        print(f"wrote {PRIVATE_KEY.relative_to(ROOT)}")

    public_der = key.public_key().public_bytes(
        encoding=serialization.Encoding.DER,
        format=serialization.PublicFormat.SubjectPublicKeyInfo)

    public_b64 = base64.b64encode(public_der).decode("ascii")
    ext_id = extension_id(public_der)

    manifest = json.loads(MANIFEST.read_text(encoding="utf-8"))
    manifest["key"] = public_b64
    MANIFEST.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    host = json.loads(HOST_MANIFEST.read_text(encoding="utf-8"))
    host["allowed_origins"] = [f"chrome-extension://{ext_id}/"]
    HOST_MANIFEST.write_text(json.dumps(host, indent=2) + "\n", encoding="utf-8")

    (ROOT / "src" / "Sluice.Extension" / "EXTENSION_ID").write_text(ext_id + "\n", encoding="utf-8")

    print(f"extension id: {ext_id}")
    print(f"updated {MANIFEST.relative_to(ROOT)} and {HOST_MANIFEST.relative_to(ROOT)}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
