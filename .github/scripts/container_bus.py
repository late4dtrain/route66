"""Self-contained, disposable Service Bus simulator for the PR bridge network."""

import base64
import re
import secrets
import ssl


# Build the MIT simulator at a fixed revision. The stock 0.10.0 binary drops
# xsi:type from correlation filter values. Reuse its typed parameter writer
# until upstream emits the wire format the Azure administration SDK expects.
REVISION = "39523d394222a694d8d1c9314bb72e50c7b650fd"
SHA512 = ("3995700ffb9869b02f23264a668a9e1c029068a6ac6f58165ea68750185830b6"
          "b52a50a5d094171dbb4c14ec3224cd425c5fa957093a74a2b32bff6335e0feb1")
CA_PATH = "/tmp/certs/emulator-ca.crt"
INSTALL = rf"""
curl --fail --silent --retry 2 --max-time 45 --output /tmp/simulator.tar.gz \
    https://codeload.github.com/gkinsman/AlmostServiceBus/tar.gz/{REVISION}
echo "{SHA512}  /tmp/simulator.tar.gz" | sha512sum --check --status
tar xzf /tmp/simulator.tar.gz --strip-components=1
writer=src/AlmostServiceBus.Core/Management/AtomXmlWriter.cs
test "$(grep -c 'filterElement.Add(propsEl);' "$writer")" = 1
sed -i '/var propsEl = new XElement/,/filterElement.Add(propsEl);/c\
                var typed = rule.CorrelationFilterProperties.ToDictionary(p => p.Key, p => (object?)p.Value);\
                filterElement.Add(new XElement(Sb + "Properties", BuildParameters(typed).Elements()));' "$writer"
dotnet build src/AlmostServiceBus.Host -c Release --disable-build-servers -p:DashboardDir=/tmp/disabled \
    -p:MinVerSkip=true -o /tmp/bin
exec dotnet /tmp/bin/AlmostServiceBus.Host.dll --DashboardPort 0 --AdminTlsEnabled true --AdminTlsPort 443 \
    --AdminTlsHosts bus --AdminTlsCertDir /tmp/certs >/dev/null 2>&1
"""

# Azure.Messaging.ServiceBus 7.18.2 uses HTTPS on 443 for administration even
# in development mode. Probe that certificate and the AMQP SASL protocol header.
PROBE = rf"""
curl --silent --noproxy '*' --cacert {CA_PATH} --max-time 4 https://bus/ --output /dev/null
exec 3<>/dev/tcp/bus/5672
printf 'AMQP\003\001\000\000' >&3
reply=$(timeout 4 dd bs=8 count=1 iflag=fullblock <&3 2>/dev/null | od -An -tx1 | tr -d '[:space:]')
test "$reply" = 414d515003010000
"""


def start(services, sdk_image: str) -> str:
    if (services.service_host("bus") != "bus" or services.images.get("bus") != sdk_image
            or not re.fullmatch(r"mcr\.microsoft\.com/dotnet/sdk:10\.0@sha256:[a-f0-9]{64}", sdk_image)):
        raise ValueError("Service Bus requires the private bridge and pinned SDK image")
    variables = {"ASB_HOST": "bus", "ASB_BIND_HOST": "0.0.0.0", "HOME": "/tmp",
                 "DOTNET_NOLOGO": "true", "DOTNET_CLI_TELEMETRY_OPTOUT": "1"}
    # The simulator's startup banner includes a sample connection string.
    options = ("--init", "--user", "1654:1654", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
               "--log-driver", "none", "--workdir", "/tmp")
    services.start_container("bus", variables, options, ("sh", "-ec", INSTALL))
    services.wait("Service Bus simulator", lambda: services.execute("bus", "bash", "-ec", PROBE))
    key = base64.b64encode(secrets.token_bytes(32)).decode("ascii")
    return ("Endpoint=sb://bus:5672/;SharedAccessKeyName=RootManageSharedAccessKey;"
            f"SharedAccessKey={key};UseDevelopmentEmulator=true")


def ca(services) -> str:
    """Return only the public trust anchor for this run, never the simulator's key material."""
    pem = services.docker("exec", services.created["bus"], "cat", CA_PATH, timeout=10)
    if len(pem) > 16384 or not re.fullmatch(
            r"-----BEGIN CERTIFICATE-----\n[A-Za-z0-9+/=\n]+\n-----END CERTIFICATE-----", pem):
        raise ValueError("Invalid Service Bus simulator CA")
    trust = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    trust.load_verify_locations(cadata=pem)
    if trust.cert_store_stats()["x509_ca"] != 1:
        raise ValueError("Expected one Service Bus simulator CA")
    return pem + "\n"
