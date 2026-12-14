"""Fail CI if the real Azure integration test classes did not run successfully."""

import sys
import xml.etree.ElementTree as ET
from pathlib import Path

required = {
    "ServiceBusNamespaceTests": [],
    "AzureTableSagaStateStoreTests": [],
    "AzureTableSagaStoreSchemaTests": [],
}

for path in Path(sys.argv[1]).glob("*.trx"):
    root = ET.parse(path).getroot()
    definitions = {}
    for test in root.findall(".//{*}UnitTest"):
        method = test.find("{*}TestMethod")
        if method is not None:
            definitions[test.get("id")] = method.get("className", "")
    for result in root.findall(".//{*}UnitTestResult"):
        class_name = definitions.get(result.get("testId"), "")
        for name in required:
            if class_name.split(",", 1)[0].endswith("." + name):
                required[name].append(result.get("outcome", ""))

failed = [name for name, outcomes in required.items() if not outcomes or any(outcome != "Passed" for outcome in outcomes)]
if failed:
    print("Azure integration tests missing or not passed: " + ", ".join(failed), file=sys.stderr)
    sys.exit(1)
print("Azure integration test classes executed and passed.")
