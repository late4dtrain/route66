import ssl
import unittest
from unittest.mock import Mock, patch

import container_bus as bus


SDK = "mcr.microsoft.com/dotnet/sdk:10.0@sha256:" + "a" * 64


class ContainerBusTests(unittest.TestCase):
    def setUp(self):
        self.services = Mock(images={"bus": SDK}, created={"bus": "b" * 64})
        self.services.service_host.return_value = "bus"
        self.services.wait.side_effect = lambda name, probe: probe()

    def test_pinned_private_simulator_checks_the_archive_before_install_and_probes_both_ports(self):
        profile = bus.start(self.services, SDK)
        service, variables, options, command = self.services.start_container.call_args.args
        self.assertEqual("bus", service)
        self.assertEqual("bus", variables["ASB_HOST"])
        self.assertEqual("0.0.0.0", variables["ASB_BIND_HOST"])
        self.assertFalse(set(options) & {"--publish", "--privileged", "--volume", "--mount"})
        self.assertEqual("none", options[options.index("--log-driver") + 1])
        self.assertEqual(("sh", "-ec"), command[:2])
        script = command[2]
        self.assertIn(bus.SHA512, script)
        self.assertLess(script.index("sha512sum --check --status"), script.index("tar xzf"))
        self.assertIn("/tar.gz/" + bus.REVISION, script)
        self.assertLess(script.index("BuildParameters(typed)"), script.index("dotnet build"))
        self.assertIn("--AdminTlsPort 443", script)
        self.services.execute.assert_called_once_with("bus", "bash", "-ec", bus.PROBE)
        self.assertIn("--cacert " + bus.CA_PATH, bus.PROBE)
        self.assertIn("https://bus/", bus.PROBE)
        self.assertIn("/dev/tcp/bus/5672", bus.PROBE)
        self.assertTrue(profile.startswith("Endpoint=sb://bus:5672/;"))
        self.assertTrue(profile.endswith(";UseDevelopmentEmulator=true"))
        self.assertTrue(profile != bus.start(self.services, SDK))

    def test_external_host_mutable_sdk_or_another_image_fails_before_start(self):
        for host, sdk, image in (("example.invalid", SDK, SDK), ("bus", SDK, SDK[:-1] + "b"),
                                 ("bus", SDK.split("@")[0], SDK.split("@")[0])):
            with self.subTest(host=host, image=image), self.assertRaises(ValueError):
                self.services.service_host.return_value = host
                self.services.images["bus"] = image
                bus.start(self.services, sdk)
        self.services.start_container.assert_not_called()

    def test_missing_simulator_fails_without_falling_back_to_a_cloud_target(self):
        self.services.execute.side_effect = RuntimeError("unavailable")
        with self.assertRaisesRegex(RuntimeError, "unavailable"):
            bus.start(self.services, SDK)
        self.services.start_container.assert_called_once()

    def test_exports_only_a_single_certificate_accepted_as_a_ca(self):
        pem = "-----BEGIN CERTIFICATE-----\nYWJj\n-----END CERTIFICATE-----"
        self.services.docker.return_value = pem
        with patch.object(ssl, "SSLContext") as factory:
            trust = factory.return_value
            trust.cert_store_stats.return_value = {"x509_ca": 1}
            self.assertEqual(pem + "\n", bus.ca(self.services))
            trust.load_verify_locations.assert_called_once_with(cadata=pem)
            trust.cert_store_stats.return_value = {"x509_ca": 0}
            with self.assertRaises(ValueError):
                bus.ca(self.services)
        self.assertEqual(2, self.services.docker.call_count)
        self.services.docker.assert_called_with("exec", "b" * 64, "cat", bus.CA_PATH, timeout=10)
        for invalid in ("", pem + "\n" + pem, pem + "unexpected data", "X" * 16385, pem):
            with self.assertRaises((ValueError, ssl.SSLError)):
                self.services.docker.return_value = invalid
                bus.ca(self.services)
