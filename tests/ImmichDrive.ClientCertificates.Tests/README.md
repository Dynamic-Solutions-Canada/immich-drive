# Client certificate harness

Checks the optional client certificate (mTLS) support. It links the production `ClientCertificates`, `ImmichClient` and `ImmichAsset`, and generates every certificate it uses in memory.

Covers:

- **Which certificates the picker offers:** Client Authentication with or without "any purpose", no enhanced key usage, an empty one, Server Authentication alone, no digital signature usage, an expired certificate and one without a private key.
- **ImmichClient behind an mTLS proxy:** a local HTTPS endpoint that, like an nginx or Caddy proxy in front of Immich, refuses any connection without a client certificate from its own CA. The selected certificate gets through and the proxy sees it and the API key; no certificate, or one from another issuer, is refused; a saved certificate that is gone fails before any connection instead of connecting without it; an `http://` address with a certificate is refused; and a redirect is not followed.

For the proxy checks, the test CA goes into the current user's .NET root store and the two client certificates into the personal store, because that is where `ImmichClient` looks them up; all three are removed afterwards. In the SDK container (`scripts/dotnet` without a host .NET) that store is inside the container. The proxy checks run on Linux only and print `SKIP` elsewhere, because adding a root certificate on Windows asks for confirmation and must never touch a developer's real stores.

Does not prove: Windows' own TLS stack (SChannel) or certificate store, the Connection page's check that refuses password-protected keys (that needs keys in a Windows store; see `docs/immich-api.md`), Explorer thumbnails through the thumbnail provider, or a real proxy and Immich server. Those need the installed app.

Run with `npm test`, or alone with `scripts/dotnet run --project tests/ImmichDrive.ClientCertificates.Tests`.
