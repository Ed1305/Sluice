# Code signing

An unsigned download manager is a hard sell. Windows SmartScreen shows a full-screen
"Windows protected your PC" warning on first run, and antivirus heuristics are unkind to an
unsigned binary that opens many connections and writes executables to disk — which is
exactly what this app does. Signing is the single biggest difference between a build people
will install and one they will not.

## What the build already does

`build.ps1` signs everything with `signtool` when you pass `-Sign`:

```powershell
# local testing with a self-signed certificate
pwsh tools\make-dev-cert.ps1 -Trust
pwsh build.ps1 -Installer -Sign -CertPath keys\sluice-dev.pfx -CertPassword dev

# a real certificate already in the certificate store
pwsh build.ps1 -Installer -Sign -Thumbprint A1B2C3...

# a real certificate as a .pfx file
pwsh build.ps1 -Installer -Sign -CertPath C:\certs\sluice.pfx -CertPassword ...
```

It signs the app binaries first, then the installer afterwards, and always countersigns with
a timestamp server. The timestamp matters more than people expect: without one, every
binary you ever signed stops validating the day the certificate expires. With one, the
signature stays good for the life of the timestamp.

The self-signed route proves the pipeline works. It does nothing for anyone else — a
self-signed certificate is only trusted on machines explicitly told to trust it.

## Getting a real certificate

Three routes, and which one is open to you depends on where you are.

### Azure Artifact Signing (formerly Trusted Signing)

Microsoft's own managed service and their recommended option for distributing outside the
Store. Around $9.99/month, which is far below a traditional certificate, and the private key
never touches your machine.

**The catch, and it matters here: individual developers are currently limited to the USA and
Canada.** Organisations are supported in the USA, Canada, the EU and the UK. From South
Africa this route is closed to an individual, and an organisation would need to be
incorporated in one of those regions. Worth re-checking before ruling it out — availability
has been widening since launch — but do not plan around it.

### OV (Organisation Validated) certificate

The traditional route from a CA such as DigiCert, Sectigo or SSL.com. Expect a few hundred
dollars a year, business documentation, and a hardware token or cloud HSM, since the CA/B
Forum rules now require the private key to live in certified hardware. This is the realistic
option from South Africa, and you need a registered business to get one — an OV certificate
is issued to an organisation, not a person.

A fresh OV certificate does not clear SmartScreen immediately. Reputation accrues per
certificate, over downloads and time. Expect warnings for the first stretch regardless.

### EV (Extended Validation) certificate

More expensive, stricter vetting, always a hardware token. The reason to pay for it is that
EV-signed binaries get SmartScreen reputation immediately rather than earning it. If you
ever sell this, that difference is worth the money; for a portfolio build it is not.

## What to do for now

Ship it unsigned and say so. A portfolio project is read, not installed by strangers, and
spending a few hundred dollars on a certificate to publish a demo is the wrong trade. Put
one line in the README explaining the SmartScreen warning and how to get past it — "More
info" then "Run anyway" — so anyone evaluating it is not stopped by a dialog.

If this ever turns into something you sell, revisit in this order: check whether Azure
Artifact Signing has reached South Africa, then price an OV certificate through whatever
company you register, and only consider EV if first-run friction is actually costing you
installs.

## Verifying a signature

```powershell
Get-AuthenticodeSignature .\dist\Sluice-Setup-0.1.0.exe | Format-List
signtool verify /pa /v .\dist\Sluice-Setup-0.1.0.exe
```

`Status: Valid` plus a timestamp is what you want. `UnknownError` on a self-signed build
just means the machine does not trust your development certificate, which is correct.
