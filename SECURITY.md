# Security policy

Fixes go into the latest release; older versions are not maintained.

Please report a vulnerability privately, not in a public issue. Include the output of `sysmon-mcp --version`, how the server or
the hook is installed, and the steps to reproduce.

1. **Preferred:** [Report a vulnerability](https://github.com/felegy/sysmon-mcp/security/advisories/new) on GitHub.
2. **By encrypted email:** write to [felegy@pm.me](mailto:felegy@pm.me) and encrypt the message with this OpenPGP key. Add your own
   public key if you want an encrypted answer.

   ```text
   3DEB 942F 4491 EA02 CDB1  B3D7 45A8 240C 14DE 6D58
   ```

   Get the key and compare its fingerprint with the one above:

   ```bash
   curl -fsS https://github.com/felegy.gpg | gpg --import
   gpg --fingerprint felegy@pm.me
   ```

What the service protects against, and what it does not, is described in the
[security page](docs/security.md).
