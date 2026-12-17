"""Check Azure test results, or all enabled services in an integration workflow run."""

import argparse
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("directory", type=Path)
parser.add_argument("--integration", action="store_true", help="also check database and RabbitMQ tests")
parser.add_argument("--azurite", action="store_true", help="check Tables without requiring Service Bus")
parser.add_argument("--sql-server", action="store_true", help="require SQL Server tests")
options = parser.parse_args()

required = {
    "AzureTableSagaStateStoreTests": [],
    "AzureTableSagaStoreSchemaTests": [],
}
if not options.azurite:
    required["ServiceBusNamespaceTests"] = []
# These classes also contain component tests. Only their integration methods count.
mixed = {
    "RabbitMqTelemetryTests": "SendingAndReceiving_ThroughTheBroker_IsOneTrace",
    "MongoDbSagaStoreIndexTests": "TheResendersQuery_ReadsTheUnsentIndexInsteadOfScanningTheCollection",
}
if options.integration:
    for name in ("RabbitMqBrokerTests", "RabbitMqReceiveBrokerTests", "RabbitMqQueryBrokerTests",
                 "RabbitMqEntityCreationBrokerTests", "RabbitMqLoggingBrokerTests",
                 "MongoDbSagaStateStoreTests", "MongoDbSagaStoreSchemaTests", "MongoDbInboxTests", "MongoDbOutboxTests",
                 "MongoDbOutboxConcurrencyTests",
                 "PostgreSqlReceiptTests", "PostgreSqlNestedDeliveryTests", "PostgreSqlSagaStateStoreTests",
                 "PostgreSqlSagaStoreSchemaTests", "PostgreSqlSerializerTests"):
        required[name] = []
    for suite, method in mixed.items():
        required[suite + "/" + method] = []
if options.sql_server:
    required["SqlServerSagaWriteTests"] = []
    required["SqlServerReceiptTests"] = []
    required["SqlServerSagaStateStoreTests"] = []
    required["SqlServerSagaStoreSchemaTests"] = []

# Both engines use the same test methods with the variable name as the theory argument.
# Use only the name's prefix since xUnit truncates long argument values in display names.
relational = ("RelationalInboxTests", "RelationalOutboxTests")
for suite in relational:
    if options.integration:
        required[suite + "/POSTGRESQL"] = []
    if options.sql_server:
        required[suite + "/SQLSERVER"] = []

for path in options.directory.glob("*.trx"):
    root = ET.parse(path).getroot()
    definitions = {}
    for test in root.findall(".//{*}UnitTest"):
        method = test.find("{*}TestMethod")
        if method is not None:
            name = method.get("className", "").split(",", 1)[0].split(".")[-1]
            if name in mixed:
                name += "/" + method.get("name", "").partition("(")[0]
            definitions[test.get("id")] = name
    for result in root.findall(".//{*}UnitTestResult"):
        name = definitions.get(result.get("testId"), "")
        if name in relational:
            for engine in ("POSTGRESQL", "SQLSERVER"):
                if "ROUTE66_" + engine in result.get("testName", ""):
                    name += "/" + engine
        if name in required:
            required[name].append(result.get("outcome", ""))

failed = [name for name, outcomes in required.items() if not outcomes or any(outcome != "Passed" for outcome in outcomes)]
if failed:
    print("Integration tests missing or not passed: " + ", ".join(failed), file=sys.stderr)
    sys.exit(1)
print(f"All {len(required)} required integration test suites executed and passed.")
