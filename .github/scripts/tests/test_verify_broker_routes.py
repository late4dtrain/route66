import json
import os
import subprocess
import sys
import unittest
from copy import deepcopy
from pathlib import Path
from unittest.mock import patch

import verify_broker_routes as routes


FIXTURES = Path(__file__).resolve().parents[3] / "build/fixtures" / "broker_routes"
BINDING = "/api/bindings/%2F/e/dinner-events/q/board"
EXCHANGE = "/api/exchanges/%2F/dinner-events"
BOARD = "/namespaces/dinners-staging/topics/dinner-events/subscriptions/board"
RULES = BOARD + "/rules"
ARM = "/subscriptions/unused/resourceGroups/unused/providers/Microsoft.ServiceBus"


class DetailedRouteTests(unittest.TestCase):
    queue = "/api/queues/%2F/projection"
    answer = "/namespaces/orders-test/queues/answers"
    subscription = "/namespaces/orders-test/topics/orders/subscriptions/projection"

    def setUp(self):
        self.required = routes.decode((FIXTURES / "required-v2.json").read_bytes())
        self.observed = routes.decode((FIXTURES / "observed-v2.json").read_bytes())

    def check(self):
        return routes.failures(self.required, self.observed.__getitem__)

    def test_detailed_snapshot_and_explicit_argument_precedence(self):
        self.assertEqual([], self.check())
        source = self.observed[self.queue]
        source["effective_policy_definition"]["dead-letter-exchange"] = "other"
        self.assertTrue(self.check())
        source["arguments"]["x-dead-letter-exchange"] = "orders.failures"
        self.assertEqual([], self.check())
        source["operator_policy"] = "unknown"
        self.assertTrue(self.check())

    def test_quorum_delivery_limit_uses_the_stricter_finite_value(self):
        queue = self.observed[self.queue]
        for explicit, policy, passes in ((5, 2, False), (7, 5, True), (5, 7, True), (-1, 5, True),
                                         (5, -1, True), (-1, -1, False), (5, True, False), (5, None, False)):
            with self.subTest(argument=explicit, policy=policy):
                queue["arguments"]["x-delivery-limit"] = explicit
                queue["effective_policy_definition"]["delivery-limit"] = policy
                self.assertEqual(passes, not self.check())

    def test_a_hidden_or_contradictory_delivery_limit_cannot_be_verified(self):
        queue = self.observed[self.queue]
        queue["arguments"].update({"x-delivery-limit": 5, "x-dead-letter-exchange": "orders.failures",
                                   "x-dead-letter-routing-key": "projection.error"})
        for change in ({"effective_policy_definition": None}, {"delivery_limit": 2},
                       {"delivery_limit": 5.0}):
            with self.subTest(change=change), patch.dict(queue, change):
                self.assertTrue(self.check())

    def test_present_queue_with_unusable_topology_fails(self):
        queue = self.observed[self.queue]
        for change in ({"durable": False, "auto_delete": True, "type": "classic", "arguments": {},
                        "effective_policy_definition": {}}, {"durable": 1}, {"auto_delete": True},
                       {"type": "classic"}, {"vhost": "elsewhere"}, {"name": "other"},
                       {"effective_policy_definition": None}, {"arguments": {"x-delivery-limit": 3}},
                       {"arguments": {"x-dead-letter-routing-key": "not-the-target"}}):
            with self.subTest(change=change), patch.dict(queue, change):
                self.assertTrue(self.check())
        del self.observed["/api/queues/%2F/projection.dlq"]
        self.assertTrue(self.check())

    def test_service_bus_must_prove_identity_status_sessions_and_complete_filter_set(self):
        for resource, change in ((self.answer, {"id": self.answer.replace("orders-test", "other")}),
                                 (self.answer, {"properties": {"status": "Active", "requiresSession": False}}),
                                 (self.answer, {"properties": {"status": "Disabled", "requiresSession": True}}),
                                 (self.subscription, {"properties": {"status": "Active"}}),
                                 (self.subscription + "/rules", {"nextLink": "private response"})):
            with self.subTest(change=change), patch.dict(self.observed[resource], change):
                failures = self.check()
                self.assertTrue(failures)
                self.assertNotIn("private response", str(failures))
        rules = self.observed[self.subscription + "/rules"]["value"]
        with patch.dict(rules[0]["properties"]["correlationFilter"]["properties"], cloudEvents_subject="other"):
            self.assertTrue(self.check())
        rules.pop()
        self.assertTrue(self.check())

    def test_missing_identity_or_denied_read_is_unverified(self):
        del self.observed[self.answer]["id"]
        self.assertTrue(self.check())
        errors = routes.failures(self.required, lambda _: (_ for _ in ()).throw(PermissionError("private response")))
        self.assertTrue(errors)
        self.assertNotIn("private response", str(errors))

    def test_a_single_rule_identity_cannot_prove_two_filters(self):
        page = self.observed[self.subscription + "/rules"]
        with patch.dict(page, nextLink=[]):
            self.assertTrue(self.check())
        first, second = page["value"]
        second.update(name=first["name"], id=first["id"])
        self.assertTrue(self.check())

    def test_contradictions_and_duplicates_fail_before_any_read(self):
        for case in ("version", "queue", "subscription", "binding", "scheduled", "limit", "answer", "deadLetter"):
            manifest = deepcopy(self.required)
            broker = manifest["rabbitmq"]
            bus = manifest["serviceBus"]
            if case == "version":
                manifest["version"] = 3
            elif case == "queue":
                broker["queues"].append(dict(broker["queues"][0], durable=False))
            elif case == "subscription":
                bus["subscriptions"] *= 2
            elif case == "binding":
                broker["bindings"] *= 2
            elif case in ("scheduled", "limit"):
                broker["queues"][0]["type"] = "classic"
                del broker["queues"][0]["scheduled" if case == "limit" else "deliveryLimit"]
            elif case == "answer":
                bus["queues"][0]["requiresSession"] = False
            else:
                broker["queues"][0]["deadLetter"]["queue"] = "absent"
            with self.subTest(case=case), self.assertRaises(ValueError):
                routes.failures(manifest, lambda _: self.fail("contacted broker"))


class BrokerRouteTests(unittest.TestCase):
    def setUp(self):
        self.requirements = routes.decode((FIXTURES / "required.json").read_bytes())
        self.snapshot = routes.decode((FIXTURES / "observed.json").read_bytes())

    def verify(self):
        return routes.failures(self.requirements, self.snapshot.__getitem__)

    def test_cli_distinguishes_verified_snapshot_missing_input_and_failed_deployment(self):
        command = [sys.executable, "-B", routes.__file__, FIXTURES / "required.json"]
        for args, expected in ((["--snapshot", FIXTURES / "observed.json"], 0),
                               (["--snapshot", FIXTURES / "required.json"], 1), ([], 2)):
            result = subprocess.run(command + args, capture_output=True, text=True)
            self.assertEqual(expected, result.returncode, result.stderr)

    def test_another_matching_binding_and_an_alternate_exchange_do_not_replace_the_required_binding(self):
        self.snapshot[EXCHANGE]["arguments"] = {"alternate-exchange": "backup"}
        self.snapshot[BINDING] = []
        self.assertEqual([f"{BINDING} 'dinner.ready' — missing binding"], self.verify())

    def test_missing_destination_wrong_binding_and_disabled_subscription_are_reported_individually(self):
        del self.snapshot["/api/queues/%2F/board"]
        self.snapshot[BINDING][0]["routing_key"] = "other"
        self.snapshot[BOARD]["properties"]["status"] = "Disabled"
        self.assertEqual(3, len(self.verify()))

    def test_wrong_vhost_exchange_type_internal_exchange_and_exchange_bindings_fail(self):
        for path, field, value in ((EXCHANGE, "vhost", "other"), (EXCHANGE, "type", "direct"),
                                   (EXCHANGE, "internal", True), (BINDING, "destination_type", "exchange")):
            resource = self.snapshot[BINDING][0] if path == BINDING else self.snapshot[EXCHANGE]
            with self.subTest(field=field), patch.dict(resource, {field: value}):
                self.assertEqual(1, len(self.verify()))

    def test_each_required_service_bus_type_needs_its_own_exact_rule(self):
        properties = self.snapshot[RULES]["value"][0]["properties"]
        for change in ({"correlationFilter": {"properties": {"cloudEvents_type": "other"}}},
                       {"filterType": "SqlFilter"}, {"action": {"sqlExpression": "SET x = 1"}},
                       {"correlationFilter": dict(properties["correlationFilter"], label="restricted")}):
            with self.subTest(change=change), patch.dict(properties, change):
                self.assertEqual(1, len(self.verify()))
        self.requirements["serviceBus"]["subscriptions"][0]["types"].append("additional")
        self.assertIn("additional", self.verify()[0])

    def test_incomplete_rule_list_cannot_pass(self):
        self.snapshot[RULES]["nextLink"] = "more"
        self.assertIn("incomplete", self.verify()[0])

    def test_subject_rules_must_cover_each_active_version_and_session_setting(self):
        sub = self.requirements["serviceBus"]["subscriptions"][0]
        sub.update(aliases=["dinner.v0"], subjects=["order/ready"], requiresSession=True)
        self.assertEqual(3, len(self.verify()))
        self.snapshot[BOARD]["properties"]["requiresSession"] = True
        rules = self.snapshot[RULES]["value"]
        custom = deepcopy(rules)
        for wire in sub["types"] + sub["aliases"]:
            rule = deepcopy(rules[0])
            rule["properties"]["correlationFilter"]["properties"] = {
                "cloudEvents_type": wire, "cloudEvents_subject": "order/ready"
            }
            rules.append(rule)
        self.assertEqual([], self.verify())
        self.assertEqual(custom, rules[:1])
        rules.pop()
        self.assertIn("dinner.v0", self.verify()[0])

    def test_invalid_filter_fields_fail_before_observation(self):
        sub = self.requirements["serviceBus"]["subscriptions"][0]
        for invalid in ({"subjects": [""]}, {"aliases": sub["types"]}, {"requiresSession": "yes"}):
            with self.subTest(invalid=invalid), patch.dict(sub, invalid), self.assertRaises(ValueError):
                routes.failures(self.requirements, lambda path: self.fail("invalid manifest was used"))

    def test_same_leaf_name_cannot_mask_the_wrong_arm_resource_or_rule(self):
        subscription = self.snapshot[BOARD]
        rule = self.snapshot[RULES]["value"][0]
        for resource, fields in (
            (subscription, {"id": ARM + BOARD.replace("dinners-staging", "other")}),
            (subscription, {"type": "Microsoft.ServiceBus/Namespaces/Queues"}),
            (rule, {"id": ARM + RULES.replace("board", "notifications") + "/dinner-ready"}),
            (rule, {"type": "Microsoft.ServiceBus/Namespaces/Topics/Subscriptions"}),
        ):
            with self.subTest(fields=fields), patch.dict(resource, fields):
                self.assertEqual(1, len(self.verify()))
        subscription["id"] = ARM + BOARD
        rule["id"] = ARM + RULES + "/dinner-ready"
        self.assertEqual([], self.verify())

    def test_live_arm_response_must_match_subscription_and_resource_group(self):
        settings = {"ROUTE66_SERVICEBUS_ARM_TOKEN": "unused", "AZURE_SUBSCRIPTION_ID": "unused",
                    "AZURE_RESOURCE_GROUP": "unused"}
        manifest = {"version": 1, "serviceBus": {"namespace": "ns", "queues": ["orders"],
                                                  "topics": [], "subscriptions": []}}
        queue = {"name": "orders", "type": "Microsoft.ServiceBus/Namespaces/Queues",
                 "properties": {"status": "Active"}}
        with patch.dict(os.environ, settings, clear=True), patch("http.client.HTTPSConnection") as connect:
            response = connect.return_value.getresponse.return_value
            response.status = 200
            for data in (queue, dict(queue, id=ARM.replace("unused", "other") + "/namespaces/ns/queues/orders")):
                response.read.return_value = json.dumps(data).encode()
                errors = routes.failures(manifest, routes.live_get)
                self.assertEqual(1, len(errors))
                self.assertNotIn("unused", errors[0])
                self.assertNotIn("other", errors[0])

    def test_one_transport_can_be_verified_with_only_its_own_settings(self):
        for transport, prefix, settings in (
            ("rabbitmq", "/api/", {"ROUTE66_RABBITMQ_MANAGEMENT_HOST": "management.invalid",
                                   "ROUTE66_RABBITMQ_MANAGEMENT_USER": "unused",
                                   "ROUTE66_RABBITMQ_MANAGEMENT_PASSWORD": "unused"}),
            ("serviceBus", "/namespaces/", {"ROUTE66_SERVICEBUS_ARM_TOKEN": "unused",
                                            "AZURE_SUBSCRIPTION_ID": "unused", "AZURE_RESOURCE_GROUP": "unused"}),
        ):
            manifest = {"version": 1, transport: self.requirements[transport]}
            responses = {path: data for path, data in self.snapshot.items() if path.startswith(prefix)}
            with self.subTest(transport=transport), patch.dict(os.environ, settings, clear=True), \
                    patch("http.client.HTTPSConnection") as connect:
                connection = connect.return_value
                response = connection.getresponse.return_value
                response.status = 200
                def body():
                    path = connection.request.call_args.args[1].split("?")[0]
                    data = deepcopy(responses[path[path.index(prefix):]])
                    if transport == "serviceBus":
                        if path.endswith("/rules"):
                            for rule in data["value"]:
                                rule.update(id=path + "/" + rule["name"],
                                            type="Microsoft.ServiceBus/Namespaces/Topics/Subscriptions/Rules")
                        else:
                            kind = "Topics/Subscriptions" if "/topics/dinner-events/subscriptions/" in path else (
                                "Topics" if "/topics/" in path else "Queues")
                            data.update(id=path, type="Microsoft.ServiceBus/Namespaces/" + kind)
                    return json.dumps(data).encode()

                response.read.side_effect = body
                self.assertEqual([], routes.failures(manifest, routes.live_get))
                self.assertEqual(len(responses), connection.close.call_count)

    def test_invalid_input_fails_before_any_get(self):
        for change in ({"version": 2}, {"serviceBus": {"topic": "typo"}}, {"rabbitmq": None}):
            invalid = dict(self.requirements, **change)
            with self.assertRaises(ValueError):
                routes.failures(invalid, lambda path: self.fail(path))
        with self.assertRaises(ValueError):
            routes.decode('{"version":1,"version":1}')

    def test_only_manifest_resources_are_read_without_following_redirects_or_exposing_error_bodies(self):
        settings = dict.fromkeys(("ROUTE66_RABBITMQ_MANAGEMENT_USER", "ROUTE66_RABBITMQ_MANAGEMENT_PASSWORD",
                                  "ROUTE66_SERVICEBUS_ARM_TOKEN", "AZURE_SUBSCRIPTION_ID", "AZURE_RESOURCE_GROUP"), "unused")
        settings["ROUTE66_RABBITMQ_MANAGEMENT_HOST"] = "management.invalid"
        with patch.dict(os.environ, settings, clear=True), patch("http.client.HTTPSConnection") as connect:
            connection = connect.return_value
            response = connection.getresponse.return_value
            response.status = 302
            errors = routes.failures(self.requirements, routes.live_get)
            self.assertEqual(len(self.snapshot), len(errors))
            self.assertTrue(all("302" in error and "unused" not in error for error in errors))
            response.read.assert_not_called()
            self.assertEqual(len(self.snapshot), connection.request.call_count)
            expected = {path if path.startswith("/api/") else ARM + path + "?api-version=2024-01-01"
                        for path in self.snapshot}
            self.assertEqual({("GET", path) for path in expected}, {c.args for c in connection.request.call_args_list})

    def test_missing_live_settings_fail_closed_without_network_access(self):
        with patch.dict(os.environ, {}, clear=True), patch("http.client.HTTPSConnection") as connect:
            before = deepcopy(self.requirements)
            self.assertEqual(len(self.snapshot), len(routes.failures(self.requirements, routes.live_get)))
            self.assertEqual(self.requirements, before)
            connect.assert_not_called()
