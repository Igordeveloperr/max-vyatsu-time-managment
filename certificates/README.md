# Public MAX TLS trust root

Source: https://gu-st.ru/content/lending/russian_trusted_root_ca_pem.crt
Official requirement: https://dev.max.ru/docs-api/

Downloaded using normal HTTPS certificate validation on 2026-12-25.
This is a public CA certificate, not a bot credential or private key.

Subject/issuer: Russian Trusted Root CA, The Ministry of Digital Development and Communications.
Validity: 2022-03-01 21:04:15 UTC through 2032-02-27 21:04:15 UTC.
Certificate SHA-256 fingerprint (DER):
D2:6D:2D:02:31:B7:C3:9F:92:CC:73:85:12:BA:54:10:35:19:E4:40:5D:68:B5:BD:70:3E:97:88:CA:8E:CF:31

File SHA-256 (PEM bytes; checked by Dockerfile):
936a43fea6e8e525bcc0f81acd9c3d21b4fc4b9b68acea7906d698005afc6504

Installed only in the application container trust store. Host trust settings are
not modified. Neither curl nor the .NET client disables certificate validation.
The server supplies the intermediate CA; only the required root is installed.

To update: obtain the replacement from the official source over validated HTTPS,
verify subject, validity and chain, then update the certificate and Dockerfile
checksum together. Do not fetch with curl -k or disable HttpClient validation.
The .gitattributes entry preserves file bytes across checkouts.
