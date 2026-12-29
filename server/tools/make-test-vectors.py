"""Writes server/test-vectors.json: known-answer values for RingHawk's encryption, made with Python's `cryptography`
package (an implementation independent of .NET), so the C# code in RingHawk.Core is checked against it.

    pip install cryptography && python server/tools/make-test-vectors.py
"""
import base64, hashlib, json, os
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.kdf.hkdf import HKDF

b64 = lambda b: base64.b64encode(b).decode()


def seal(key, plaintext, aad, nonce):
    return "v1." + b64(nonce + AESGCM(key).encrypt(nonce, plaintext, aad.encode()))


def hkdf(secret, info, salt=b""):
    return HKDF(hashes.SHA256(), 32, salt or None, info.encode()).derive(secret)


def spki(pub):
    return pub.public_bytes(serialization.Encoding.DER, serialization.PublicFormat.SubjectPublicKeyInfo)


def pkcs8(priv):
    return priv.private_bytes(serialization.Encoding.DER, serialization.PrivateFormat.PKCS8, serialization.NoEncryption())


v = {}
# ----- Account (same scheme as TaskHawk, RingHawk labels) -----
password = "correct horse battery staple ✓"
kdf_salt = bytes(range(16))
iterations = 1000
master = hashlib.pbkdf2_hmac("sha256", password.encode(), kdf_salt, iterations, 64)
auth, kek = master[:32], master[32:]
data_key = bytes(range(100, 132))
wrap_nonce = bytes(range(200, 212))
record = '{"Id":"abc","Title":"Call Mom on Sunday","Important":true}'
record_nonce = bytes(range(1, 13))
recovery = bytes(range(50, 70))
v.update({
    "password": password, "kdfSalt": b64(kdf_salt), "iterations": iterations,
    "authSecret": b64(auth), "kek": b64(kek), "dataKey": b64(data_key), "wrapNonce": b64(wrap_nonce),
    "wrappedKey": seal(kek, data_key, "rh-key-v1", wrap_nonce),
    "record": record, "recordNonce": b64(record_nonce),
    "recordPayload": seal(data_key, record.encode(), "rh-rec-v1:settings:abc", record_nonce),
    "recoveryKeyBytes": b64(recovery),
    "recoveryKeyText": "-".join(base64.b32encode(recovery).decode()[i:i + 4] for i in range(0, 32, 4)),
    "recoveryAuth": b64(hkdf(recovery, "rh-recovery-auth")),
    "recoveryKek": b64(hkdf(recovery, "rh-recovery-kek")),
})

# ----- Person-to-person (RingHawk) -----
def key(d):
    return ec.derive_private_key(d, ec.SECP256R1())

alice = key(0x1A2B3C4D5E6F708192A3B4C5D6E7F8091A2B3C4D5E6F708192A3B4C5D6E7F809)
bob = key(0x2B3C4D5E6F708192A3B4C5D6E7F8091A2B3C4D5E6F708192A3B4C5D6E7F8091A)
ephemeral = key(0x3C4D5E6F708192A3B4C5D6E7F8091A2B3C4D5E6F708192A3B4C5D6E7F8091A2B)
conv_id = "0123456789abcdef0123456789abcdef"
msg_id = "fedcba9876543210fedcba9876543210"
conv_key = bytes(range(10, 42))
box_nonce = bytes(range(70, 82))
eph_spki, bob_spki = spki(ephemeral.public_key()), spki(bob.public_key())
shared = ephemeral.exchange(ec.ECDH(), bob.public_key())
box_key = hkdf(shared, "rh-box-v1", salt=eph_spki + bob_spki)
box_aad = f"rh-convkey-v1:{conv_id}:1"
boxed = "b1." + b64(eph_spki + box_nonce + AESGCM(box_key).encrypt(box_nonce, conv_key, box_aad.encode()))
message = '{"type":"text","text":"Are we still on for 7:30 PM? 📞"}'
msg_nonce = bytes(range(90, 102))
identity_nonce = bytes(range(110, 122))
v.update({
    "alicePublic": b64(spki(alice.public_key())), "alicePrivate": b64(pkcs8(alice)),
    "bobPublic": b64(bob_spki), "bobPrivate": b64(pkcs8(bob)),
    "ephemeralPrivate": b64(pkcs8(ephemeral)),
    "conversationId": conv_id, "messageId": msg_id, "conversationKey": b64(conv_key), "boxNonce": b64(box_nonce),
    "boxedForBob": boxed,
    "message": message, "messageNonce": b64(msg_nonce),
    "messagePayload": seal(conv_key, message.encode(), f"rh-msg-v1:{conv_id}:{msg_id}", msg_nonce),
    "identityNonce": b64(identity_nonce),
    "aliceIdentitySealed": seal(data_key, pkcs8(alice), "rh-identity-v1", identity_nonce),
})

out = os.path.join(os.path.dirname(__file__), "..", "test-vectors.json")
with open(out, "w", encoding="utf-8") as f:
    json.dump(v, f, indent=2, ensure_ascii=False)
    f.write("\n")
print("wrote", os.path.normpath(out))
