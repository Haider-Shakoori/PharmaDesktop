"""Encrypt QA build artifacts for the requesting operator; this key is transport-only."""
import pathlib
import sys
import os
import zipfile
import tempfile
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import padding
from cryptography.hazmat.primitives.ciphers.aead import AESGCM

source = pathlib.Path(sys.argv[1])
dest = pathlib.Path(sys.argv[2])
dest.mkdir(parents=True, exist_ok=True)
files = sorted(source.iterdir())
assert files and all(p.is_file() and not p.is_symlink() for p in files)
public_key = serialization.load_pem_public_key(b"""-----BEGIN PUBLIC KEY-----
MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEA7hveW1xiO6GP2yZ+CCz4
743yQYJ/7wmZRVgo3C0KjII2o4HMGppntwEAs2XmIDzrdEzDxjG/hwUETrv3K0s2
pN8wrQHbBZy4gUojR7Z87DOW/1kXmlFuWMVm9eJg6xsJRyQa+wnF6ScVcDgzfrSD
kFfKrhsQNd4IUSEf/Dt7IEzT38aP3mbb2XyIDErx5wz6a4MsAwFI0zyXhYo6Ua4f
PK6R6MV3Get9RERs+03FQRGCLevhZFVmXFgO9WA031GEtxzLn0zIypeVjS9TIaQY
H9WlT2IPECYOV8eQNOTA0MtURPprazeRX9YhK52sdTCMjSTmjzzrklWls24cYYJ+
sBb+2mw6NO9+IyLVWdLAoWbxUSUGvdClCmXitovh4GWHXnV7mReLS4NdfU1ZXgNO
J1nGYR0saknadgUZmWdjZBZnP26zVIHwcFTuxpOGljesTuKunI/r2nQw3eoQ2pUh
HmOTLcjS9sWhdtb079h7+6oAP+eMPm1aUqu9fiJbrrMJAgMBAAE=
-----END PUBLIC KEY-----
""")
with tempfile.TemporaryDirectory() as tmp:
    archive = pathlib.Path(tmp) / "qa.zip"
    with zipfile.ZipFile(archive, "w", compression=zipfile.ZIP_STORED) as z:
        for p in files:
            z.write(p, p.name)
    data = archive.read_bytes()
    if len(data) > 1024 * 1024 * 1024:
        raise ValueError("QA archive too large")
    key = AESGCM.generate_key(bit_length=256)
    nonce = os.urandom(12)
    wrapped = public_key.encrypt(key, padding.OAEP(mgf=padding.MGF1(hashes.SHA256()), algorithm=hashes.SHA256(), label=None))
    ciphertext = AESGCM(key).encrypt(nonce, data, b"DARMALTOON-QA-TRANSPORT-V1")
    (dest / "wrapped-key.bin").write_bytes(wrapped)
    (dest / "nonce.bin").write_bytes(nonce)
    (dest / "payload.aesgcm").write_bytes(ciphertext)
print("Authenticated encryption complete; no plaintext build files uploaded.")
