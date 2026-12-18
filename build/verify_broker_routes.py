"""Compare required RabbitMQ and Service Bus destinations with read-only GET results."""

import argparse
import base64
import http.client
import json
import os
import sys
from pathlib import Path
from urllib.parse import quote, unquote


class Unverified(Exception):
    """Safe diagnostic. Never include management responses or credentials."""


def unique_fields(pairs):
    result = dict(pairs)
    if len(result) != len(pairs):
        raise ValueError("Duplicate JSON property")
    return result


def decode(content):
    return json.loads(content, object_pairs_hook=unique_fields)


def segment(name):
    if not isinstance(name, str) or not name.strip() or name in (".", "..") or not name.isprintable():
        raise ValueError("Invalid resource name")
    return quote(name, safe="")


def setting(name):
    value = os.environ.get(name)
    if not value or not value.strip():
        raise Unverified(f"set {name}")
    return value


def verify_arm_identity(resource, path, scope=None):
    # ARM returns the leaf name separately. A queue, a topic and a subscription
    # can share it, including across namespaces. Check the resource hierarchy too.
    resource_type = "Microsoft.ServiceBus/" + "/".join(path.strip("/").split("/")[::2])
    if scope is not None or "type" in resource:
        if resource["type"].casefold() != resource_type.casefold():
            raise Unverified("wrong Service Bus resource type")
    if scope is not None or "id" in resource:
        resource_id = resource["id"].casefold()
        expected = unquote(path, errors="strict").casefold()
        if scope is not None:
            expected = unquote(scope, errors="strict").casefold() + expected
        else:
            # Exported snapshots can omit the subscription and resource group.
            resource_id = resource_id.partition("/providers/microsoft.servicebus")[2] or resource_id
        if resource_id != expected:
            raise Unverified("wrong Service Bus resource identity")


def verify_arm_response(data, path, scope=None, detailed=False):
    def identity(item, target):
        if detailed and ("type" not in item or "id" not in item):
            raise Unverified("unverifiable Service Bus resource identity")
        verify_arm_identity(item, target, scope)

    # Only the rule list has a trailing collection with no corresponding name.
    if len(path.strip("/").split("/")) % 2:
        seen = set()
        for rule in data["value"]:
            identity(rule, path + "/" + segment(rule["name"]))
            if detailed and rule["name"].casefold() in seen:
                raise Unverified("duplicate Service Bus rule identity")
            seen.add(rule["name"].casefold())
    else:
        identity(data, path)


def live_get(path):
    # Credentials and host come only from the deployment environment. HTTPSConnection
    # does not follow redirects, so a broker cannot forward credentials to another host.
    scope = None
    if path.startswith("/api/"):
        host = setting("ROUTE66_RABBITMQ_MANAGEMENT_HOST")
        if any(c in host for c in "/@?#"):
            raise Unverified("expected management host and optional TLS port")
        user = setting("ROUTE66_RABBITMQ_MANAGEMENT_USER")
        password = setting("ROUTE66_RABBITMQ_MANAGEMENT_PASSWORD")
        auth = "Basic " + base64.b64encode(f"{user}:{password}".encode()).decode("ascii")
    else:
        host = "management.azure.com"
        subscription = segment(setting("AZURE_SUBSCRIPTION_ID"))
        group = segment(setting("AZURE_RESOURCE_GROUP"))
        scope = f"/subscriptions/{subscription}/resourceGroups/{group}/providers/Microsoft.ServiceBus"
        auth = "Bearer " + setting("ROUTE66_SERVICEBUS_ARM_TOKEN")

    connection = http.client.HTTPSConnection(host, timeout=15)
    try:
        target = scope + path + "?api-version=2024-01-01" if scope else path
        connection.request("GET", target, headers={"Authorization": auth, "Accept": "application/json"})
        response = connection.getresponse()
        if response.status == 404:
            raise Unverified("missing (HTTP 404)")
        if response.status != 200:
            raise Unverified(f"unverifiable (HTTP {response.status})")
        data = decode(response.read())
        if scope:
            verify_arm_response(data, path, scope)
        return data
    finally:
        connection.close()


def fields(item, *names):
    if not isinstance(item, dict) or set(item) != set(names):
        raise ValueError("Wrong manifest fields")
    return (item[name] for name in names)


def names(values):
    if not isinstance(values, list):
        raise ValueError("Expected a list")
    for name in values:
        segment(name)
    if len(values) != len(set(values)):
        raise ValueError("Duplicate name")
    return values


def queue_requirements(values, rabbit):
    if not isinstance(values, list):
        raise ValueError("Expected queue descriptions")
    declarations = {}
    for queue in values:
        required = {"name", "durable", "autoDelete", "type"} if rabbit else {"name", "requiresSession"}
        optional = {"scheduled", "deliveryLimit", "deadLetter"} if rabbit else {"answerQueue"}
        if not isinstance(queue, dict) or not required <= queue.keys() or queue.keys() - required - optional:
            raise ValueError("Invalid queue fields")
        name = queue["name"]
        segment(name)
        if name in declarations:
            raise ValueError("Duplicate queue")
        declarations[name] = queue
        if rabbit:
            if any(type(queue.get(field, False)) is not bool for field in ("durable", "autoDelete", "scheduled")):
                raise ValueError("Invalid queue flags")
            if "deliveryLimit" in queue and (type(queue["deliveryLimit"]) is not int or queue["deliveryLimit"] < 1):
                raise ValueError("Invalid delivery limit")
            if queue["type"] == "quorum":
                if not queue["durable"] or queue["autoDelete"]:
                    raise ValueError("Quorum queues must be durable and persistent")
            elif queue["type"] != "classic" or queue.get("scheduled") or "deliveryLimit" in queue:
                raise ValueError("Invalid queue type for the selected delivery policy")
        elif (type(queue["requiresSession"]) is not bool or type(queue.get("answerQueue", False)) is not bool
              or queue.get("answerQueue") and not queue["requiresSession"]):
            raise ValueError("Answer queues require sessions")
    return declarations


def validate_dead_letters(queues, exchanges, bindings):
    for name, queue in queues.items():
        if "deadLetter" not in queue:
            continue
        exchange, key, target = fields(queue["deadLetter"], "exchange", "routingKey", "queue")
        segment(key)
        segment(target)
        if target == name or target not in queues:
            raise ValueError("Expected a distinct, declared dead-letter queue")
        if exchange == "":
            if key != target:
                raise ValueError("The default exchange routes by queue name")
        elif exchange not in exchanges or (exchange, target, key) not in bindings:
            raise ValueError("Declare the dead-letter exchange and exact target binding")


def checks(manifest):
    """Validate the complete manifest before contacting either service."""
    if (not isinstance(manifest, dict) or type(manifest.get("version")) is not int or manifest["version"] not in (1, 2)
            or set(manifest) - {"version", "rabbitmq", "serviceBus"}):
        raise ValueError("Invalid manifest version or transport")
    detailed = manifest["version"] == 2
    if "rabbitmq" in manifest:
        vhost, exchanges, queues, bindings = fields(manifest["rabbitmq"], "virtualHost", "exchanges", "queues", "bindings")
        scope = segment(vhost)
        if not isinstance(exchanges, dict) or not isinstance(bindings, list):
            raise ValueError("Expected exchange types and a list of bindings")
        for exchange, kind in exchanges.items():
            if kind not in ("topic", "direct", "fanout"):
                raise ValueError("Unsupported exchange type")
            yield f"/api/exchanges/{scope}/{segment(exchange)}", "exchange", (vhost, exchange, kind)
        declarations = queue_requirements(queues, True) if detailed else dict.fromkeys(names(queues))
        for queue, specification in declarations.items():
            yield f"/api/queues/{scope}/{segment(queue)}", "queue", (vhost, queue, specification)
        declared_bindings = set()
        for binding in bindings:
            exchange, queue, key = fields(binding, "exchange", "queue", "bindingKey")
            if (exchange not in exchanges or queue not in declarations or not isinstance(key, str)
                    or not key.isprintable() or (exchange, queue, key) in declared_bindings):
                raise ValueError("A binding must refer to a required exchange and queue")
            declared_bindings.add((exchange, queue, key))
            path = f"/api/bindings/{scope}/e/{segment(exchange)}/q/{segment(queue)}"
            yield path, "binding", (vhost, exchange, queue, key)
        if detailed:
            validate_dead_letters(declarations, exchanges, declared_bindings)
        if not exchanges and not queues:
            raise ValueError("Empty RabbitMQ requirements")

    if "serviceBus" in manifest:
        namespace, topics, queues, subscriptions = fields(manifest["serviceBus"], "namespace", "topics", "queues", "subscriptions")
        root = "/namespaces/" + segment(namespace)
        declarations = queue_requirements(queues, False) if detailed else dict.fromkeys(names(queues))
        topics = names(topics)
        if detailed and len({n.casefold() for n in [*topics, *declarations]}) != len(topics) + len(declarations):
            raise ValueError("Conflicting Service Bus name")
        for name in topics:
            yield f"{root}/topics/{segment(name)}", "entity", (name,)
        for name, specification in declarations.items():
            yield f"{root}/queues/{segment(name)}", "entity", (name, specification and specification["requiresSession"])
        if not isinstance(subscriptions, list) or not (topics or queues):
            raise ValueError("Expected Service Bus entities and a list of subscriptions")
        seen = set()
        for subscription in subscriptions:
            if not isinstance(subscription, dict) or set(subscription) - {
                "topic", "name", "types", "aliases", "subjects", "requiresSession"
            } or not {"topic", "name", "types"} <= subscription.keys():
                raise ValueError("Wrong subscription fields")
            topic, name, types = subscription["topic"], subscription["name"], names(subscription["types"])
            segment(name)
            if (topic, name.casefold()) in seen or detailed and "requiresSession" not in subscription:
                raise ValueError("Duplicate subscription or missing session requirement")
            seen.add((topic, name.casefold()))
            aliases = names(subscription.get("aliases", []))
            subjects = subscription.get("subjects", [])
            sessions = subscription.get("requiresSession")
            if set(types) & set(aliases) or aliases and not types:
                raise ValueError("An alias must be distinct from the current types")
            if (not isinstance(subjects, list) or
                    any(not isinstance(s, str) or not s.strip() or not s.isprintable() or
                        len(s.encode("utf-8")) > 512 for s in subjects) or
                    len(set(subjects)) != len(subjects) or subjects and not types):
                raise ValueError("Invalid event subjects")
            if "requiresSession" in subscription and type(sessions) is not bool:
                raise ValueError("Expected a Boolean requiresSession")
            if topic not in topics:
                raise ValueError("A subscription must refer to a required topic")
            path = f"{root}/topics/{segment(topic)}/subscriptions/{segment(name)}"
            yield path, "entity", (name, sessions)
            for message_type in types + aliases:
                for subject in subjects or [None]:
                    yield path + "/rules", "filter", (message_type, subject)


def selected_type(rule):
    # Match ServiceBusEntityCreator's plain correlation filter, regardless of rule name.
    properties = rule["properties"]
    if properties.get("filterType") != "CorrelationFilter" or properties.get("action") not in (None, {}):
        return None
    correlation = properties["correlationFilter"]
    if any(key != "properties" and value is not None and (key != "requiresPreprocessing" or value is not False)
           for key, value in correlation.items()):
        return None
    attributes = correlation["properties"]
    if set(attributes) == {"cloudEvents_type"} and isinstance(attributes["cloudEvents_type"], str):
        return attributes["cloudEvents_type"], None
    if (set(attributes) == {"cloudEvents_type", "cloudEvents_subject"} and
            all(isinstance(value, str) for value in attributes.values())):
        return attributes["cloudEvents_type"], attributes["cloudEvents_subject"]
    return None


def verify_queue(data, queue):
    if (data.get("durable") is not queue["durable"] or data.get("auto_delete") is not queue["autoDelete"]
            or data.get("type") != queue["type"]):
        raise Unverified("wrong or unobservable durability, auto-delete or queue type")
    arguments = data["arguments"]
    if not isinstance(arguments, dict) or arguments.get("x-queue-type", queue["type"]) != queue["type"]:
        raise Unverified("conflicting or unobservable queue arguments")

    def effective(key):
        explicit = "x-" + key
        policy = data.get("effective_policy_definition")
        # A named operator policy can override client arguments. Require a visible
        # definition and reject conflicts rather than guessing which value won.
        if data.get("operator_policy"):
            if not isinstance(policy, dict) or (key in policy and explicit in arguments and
                                                arguments[explicit] != policy[key]):
                raise Unverified("unverifiable operator policy")
        if explicit in arguments:
            return arguments[explicit]
        if not isinstance(policy, dict) or key not in policy:
            raise Unverified("unobservable effective queue policy")
        return policy[key]

    if "deliveryLimit" in queue:
        # Quorum queues combine the argument and the effective policy differently
        # from dead-letter arguments. A finite limit wins over -1 (unlimited).
        policy = data.get("effective_policy_definition")
        if not isinstance(policy, dict):
            if data.get("policy") or data.get("operator_policy") or policy is not None:
                raise Unverified("unobservable delivery limit policy")
            policy = {}
        limits = [source[key] for source, key in ((arguments, "x-delivery-limit"), (policy, "delivery-limit"))
                  if key in source]
        if not limits or any(type(value) is not int or value < -1 for value in limits):
            raise Unverified("unobservable delivery limit")
        limit = min((value for value in limits if value >= 0), default=-1)
        reported = data.get("delivery_limit", limit)
        if type(reported) is not int or reported != limit or limit != queue["deliveryLimit"]:
            raise Unverified("wrong delivery limit")
    if "deadLetter" in queue:
        dead = queue["deadLetter"]
        if (effective("dead-letter-exchange") != dead["exchange"] or
                effective("dead-letter-routing-key") != dead["routingKey"]):
            raise Unverified("wrong dead-letter exchange or routing key")


def verify(data, kind, expected):
    if kind == "entity":
        if data["name"] != expected[0] or data["properties"]["status"] != "Active":
            raise Unverified("wrong entity or inactive")
        if len(expected) > 1 and expected[1] is not None and data["properties"].get("requiresSession") is not expected[1]:
            raise Unverified("session setting missing or incorrect")
    elif kind == "filter":
        if data.get("nextLink") not in (None, "") or not isinstance(data["value"], list):
            raise Unverified("unverifiable rule list (incomplete)")
        types = [selected_type(rule) for rule in data["value"]]
        if expected not in types:
            raise Unverified("unverifiable custom filter or action" if None in types else "missing type filter")
    elif kind == "binding":
        if not isinstance(data, list):
            raise Unverified("unverifiable binding list")
        for binding in data:
            if (binding["destination_type"] == "queue" and
                    (binding["vhost"], binding["source"], binding["destination"], binding["routing_key"]) == expected):
                return
        raise Unverified("missing binding")
    else:
        if (data["vhost"], data["name"]) != expected[:2]:
            raise Unverified("wrong virtual host or name")
        if kind == "queue" and expected[2] is not None:
            verify_queue(data, expected[2])
        if kind == "exchange" and (data["type"] != expected[2] or data["internal"] is not False):
            raise Unverified("wrong exchange type or internal exchange")


def failures(manifest, read):
    required = list(checks(manifest))
    if not required:
        raise ValueError("Empty requirements")
    observations = {}
    errors = []
    detailed = manifest["version"] == 2
    for number, (path, kind, expected) in enumerate(required, 1):
        label = f"{path} {expected[-1]!r}" if kind in ("binding", "filter") else path
        if kind == "filter":
            label = f"{path} {expected[0]!r}" + (f" subject {expected[1]!r}" if expected[1] else "")
        if detailed:
            label = f"check {number} ({kind})"
        try:
            if path not in observations:
                data = read(path)
                if kind in ("entity", "filter"):
                    verify_arm_response(data, path, detailed=detailed)
                observations[path] = data
            verify(observations[path], kind, expected)
        except Unverified as error:
            errors.append(f"{label} — {error}")
        except (KeyError, ValueError, TypeError, AttributeError, OSError, http.client.HTTPException):
            errors.append(f"{label} — unverifiable (unavailable or invalid response)")
    return errors


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("manifest", type=Path)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--live", action="store_true", help="GET each required resource over HTTPS")
    mode.add_argument("--snapshot", type=Path, help="offline JSON map of request paths to GET results")
    args = parser.parse_args()
    try:
        manifest = decode(args.manifest.read_bytes())
        read = live_get
        if args.snapshot:
            snapshot = decode(args.snapshot.read_bytes())
            if not isinstance(snapshot, dict):
                raise ValueError("Expected a snapshot object")
            read = snapshot.__getitem__
        errors = failures(manifest, read)
    except (OSError, TypeError, ValueError, KeyError):
        parser.error("invalid manifest or snapshot, see build/broker-routes.md")
    for error in errors:
        print(error, file=sys.stderr)
    if not errors:
        print("Verified required broker destinations against " + ("live resources." if args.live else "the snapshot."))
        if "rabbitmq" in manifest:
            print("RabbitMQ: virtual host, names, exchange types and exact bindings.")
            print("Queues: " + ("presence only." if manifest["version"] == 1 else
                  "durability, auto-delete, type and declared delivery limits and dead-letter routes."))
        if "serviceBus" in manifest:
            print("Service Bus: active entities, declared sessions and type, alias and subject rules.")
            if manifest["version"] == 2:
                print("Verified ARM identities and queue and subscription session modes.")
    return int(bool(errors))


if __name__ == "__main__":
    sys.exit(main())
