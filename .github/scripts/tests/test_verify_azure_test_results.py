import contextlib
import io
import runpy
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import local_results


SCRIPT = Path(__file__).resolve().parents[1] / "verify_azure_test_results.py"
LOCK_LOSS = "ServiceBusNamespaceTests/ExpiredLock_FailsCompletionAfterTheCallbackReturns"
BUS_BATCH = "ServiceBusNamespaceTests/BatchedCommandsReachTheirQueueWithTheirOriginalIds"
CLASSES = (LOCK_LOSS, BUS_BATCH, "AzureTableSagaStateStoreTests", "AzureTableSagaStoreSchemaTests")
RABBITMQ_SCENARIOS = (
    "RabbitMqBrokerTests/AnUnboundExchangeReturnsARequiredEvent",
    "RabbitMqBrokerTests/PooledBatchesStopAtMandatoryReturnsAndRecoverAfterBinding",
    "RabbitMqBrokerTests/ARequiredEventReachesEveryMatchingQueue",
    "RabbitMqBrokerTests/ACommittedReturnedEventIsRetriedAfterItsBindingIsRestored",
    "RabbitMqReceiveBrokerTests/BrokerCancellation_ReattachesOneConsumerToTheRestoredQueue",
    "RabbitMqReceiveBrokerTests/ChannelShutdown_ReattachesOneConsumerToTheExistingQueue",
    "RabbitMqQueryBrokerTests/RemovedReplyQueue_DoesNotRedeliverOrBlockTheNextQuery",
    "RabbitMqProducerBrokerTests/ConfirmationBeforeCheckpoint_ReplaysTheSameIdAndProtectsTheConsumer",
    "RabbitMqRecoveryBrokerTests/TransientEventIsAcknowledgedThenRetriedByAFreshWorkerWithoutRepublishing",
    "RabbitMqEndpointBrokerTests/NamedSubscribersReceiveIndependentCopiesAcrossVersions",
)
RABBITMQ_IMPORTS = tuple(
    f"RabbitMqRecoveryBrokerTests/DeadLettersAreImportedOnlyAfterDurableHandoff(provision: {provision})"
    for provision in (False, True)
)
SERVICE_BUS_IMPORTS = tuple(
    f"ServiceBusRecoveryNamespaceTests/DeadLettersAreImportedOnlyAfterDurableHandoff(subscription: {subscription})"
    for subscription in (False, True)
) + ("ServiceBusEndpointNamespaceTests/NamedSessionSubscribersReceiveOnlyMatchingVersionsInOrder",)
RECOVERY_STORES = tuple(
    f"{case}(ROUTE66_{engine})"
    for case in ("RecoveryStoreTests/HandoffSurvivesRestartAndOnlyTheCurrentLeaseCanFinish",
                 "RecoveryStoreTests/EndpointPagingUsesTheScopedStoreIndex",
                 "IncidentTests/AuthorizedResumeSurvivesRestartAndPreservesEndpointIsolation")
    for engine in ("SQLSERVER", "POSTGRESQL", "MONGODB")
)
BROKER_SUITES = ("RabbitMqEntityCreationBrokerTests", "RabbitMqLoggingBrokerTests")
SAGA_IDENTITY_SCENARIOS = (
    "SqlServerSagaIdentityTests/ReadPageAsync_SkipsIncompleteUtf16Identities",
    "SqlServerSagaIdentityTests/ExactKeysSeparateNamesAndKeysAfterRepeatedCreation",
    "SqlServerSagaIdentityTests/AChangedIndexCannotTurnAConflictIntoAnApparentlySuccessfulInsert",
    "SqlServerSagaIdentityTests/PendingMessagesKeepExactKeysAcrossStoreRestart",
)
MIXED = (
    "MongoDbSagaStoreIndexTests/ReadPageAsync_SkipsDocumentsThatCannotBeLoaded",
    "RabbitMqTelemetryTests/SendingAndReceiving_ThroughTheBroker_IsOneTrace",
    "MongoDbSagaStoreIndexTests/TheResendersQuery_ReadsTheUnsentIndexInsteadOfScanningTheCollection",
    "MongoDbSagaStoreIndexTests/PendingLookup_SkipsAnArrayContainingAStringAndFindsTheMatchingBatch",
)
MONGO_OWNERSHIP = (
    "MongoDbInboxTests/MalformedReceiptsDoNotDistortExpiryOrBlockCleanup",
    "MongoDbOutboxTests/AnArrayOwnerCannotBeObservedClaimedOrPurgedAsAnIndividualOwner",
)
MONGO_PRODUCERS = (
    "MongoDbOutboxTests/TwoReplicasReadTheSameDueWorkWithoutClaimingIt",
    "MongoDbOutboxTests/BorrowedProducer_StagesWithoutOwningTheSession",
    "MongoDbOutboxTests/ProducerSchedules_RetainTheLedgerUntilTheLastChildFinishes",
    "MongoDbOutboxTests/ProducerReservations_RequireAnActiveTransactionOnTheConfiguredClient",
    "MongoDbOutboxTests/ScheduledHandlerWork_FencesExpiredLeasesAndCannotBeCancelledAfterDeferral",
    "MongoDbOutboxTests/IncompleteReceiptsCannotBeClaimedOrPurged",
    "MongoDbOutboxTests/InvalidRecoveryFieldsDoNotBlockHealthyClaimsOrQuarantinePages",
    "MongoDbOutboxTests/SavedEventsUpgradeOnlyThroughRegisteredOutgoingMigrations",
    "MongoDbOutboxTests/QuarantineAndResumePreserveTheFailedCursorAndScheduledChild",
)
RELATIONAL_PRODUCERS = (
    "RelationalProducerTests/TwoReplicasReadTheSameDueWorkWithoutClaimingIt",
    "RelationalProducerTests/BorrowedTransactionsLeaveCommitAndRollbackToTheCaller",
    "RelationalProducerTests/InactiveOrUnrelatedTransactionsCannotReserveAnOperation",
    "RelationalProducerTests/OwnedOperationsReserveOnceAndRetainSchedulesUntilCancellation",
    "RelationalProducerTests/RepeatedInitializationPreservesPendingBatchesAndSchedules",
    "RelationalProducerTests/RejectedCancellationLeavesDueWorkClaimableBeforeTheCallerCommits",
    "RelationalProducerTests/QuarantineAndResumePreserveTheFailedCursorAndScheduledChild",
    "RelationalProducerTests/ScheduledChildrenFenceStaleLeasesAndProtectTheirParent",
    "RelationalProducerTests/SavedEventsUpgradeOnlyThroughRegisteredOutgoingMigrations",
    "RelationalInboxTests/IndependentEndpointsDeferGapsWithoutRepeatingProjectionEffects",
    "EntityFrameworkProducerTests/RetryingTheWholeTransactionCommitsOneOrderAndOneBatch",
)
SERIALIZER_CASES = tuple(
    f"PostgreSqlSerializerTests/{method}(useOutbox: {outbox}, {parameter}: {command})"
    for method, parameter in (
        ("OrdinaryDeliveryChecksItsReceiptAndReleasesTheConnectionBeforeDecoding", "command"),
        ("MixedDeliverySharesOneConnectionWithTheSerializerAndSkipsReadingCommittedDuplicates", "decoratedCommand"),
    )
    for outbox in (False, True) for command in (False, True)
)
RELIABILITY = (
    "AzureTableSagaStateStoreTests/ReadPageAsync_AliasesCannotSkipCanonicalRows",
    *SERIALIZER_CASES,
    *(f"{engine}SagaStateStoreTests/ReadPageAsync_PreservesExclusiveProgressAndScope"
      for engine in ("AzureTable", "MongoDb", "PostgreSql", "SqlServer")),
    *(f"{engine}SagaStateStoreTests/Deadline_QuarantineAndResumeFenceCompetingWorkers"
      for engine in ("AzureTable", "MongoDb", "PostgreSql", "SqlServer")),
)
SERVICES = (
    *RELIABILITY,
    "AzureTableSagaStateStoreTests/ADeadlineExceedingTheHistoryLimitCannotAdvanceTheEntity",
    "MongoRecoveryShapeTests/ArrayFieldsCannotBlockScansOrAllowClaimsOrPurges",
    *RECOVERY_STORES, *RABBITMQ_IMPORTS,
    *(f"{engine}SagaStateStoreTests/Replay_PreservesIdentityWhenThePublishingClassIsRenamed"
      for engine in ("AzureTable", "MongoDb", "PostgreSql", "SqlServer")),
    *(f"{engine}SagaStateStoreTests/FindMaintenanceKeysAsync_ProtectsOrderAndExpiryAcrossWrites"
      for engine in ("AzureTable", "MongoDb", "PostgreSql", "SqlServer")),
    *CLASSES[2:], *BROKER_SUITES, *MIXED, *RABBITMQ_SCENARIOS, "RabbitMqBrokerTests", "RabbitMqReceiveBrokerTests", "RabbitMqQueryBrokerTests",
    "MongoDbSagaStateStoreTests", "MongoDbSagaStoreSchemaTests", "MongoDbInboxTests", "MongoDbOutboxTests",
    "MongoDbOutboxConcurrencyTests", *MONGO_PRODUCERS, *MONGO_OWNERSHIP,
    "PostgreSqlReceiptTests", "PostgreSqlNestedDeliveryTests", "PostgreSqlSagaStateStoreTests", "PostgreSqlSagaStoreSchemaTests", "PostgreSqlSerializerTests",
    "RelationalInboxTests/ROUTE66_POSTGRESQL", "RelationalOutboxTests/ROUTE66_POSTGRESQL",
    "SqlServerSagaWriteTests", *SAGA_IDENTITY_SCENARIOS, "SqlServerReceiptTests", "SqlServerSagaStateStoreTests", "SqlServerSagaStoreSchemaTests",
    "RelationalInboxTests/ROUTE66_SQLSERVER", "RelationalOutboxTests/ROUTE66_SQLSERVER",
    *(f"{method}(ROUTE66_{engine})" for method in RELATIONAL_PRODUCERS for engine in ("POSTGRESQL", "SQLSERVER")),
)


class VerifyAzureResultsTests(unittest.TestCase):
    def check_results(self, outcomes, classes=CLASSES, *args):
        def class_name(name):
            suite = name.partition("/")[0]
            if suite.startswith("RabbitMq"):
                return "Late4dTrain.Route66.RabbitMq.Tests." + suite
            if suite.startswith("ServiceBus"):
                return "Late4dTrain.Route66.AzureServiceBus.Tests." + suite
            if suite == "IncidentTests":
                return "Late4dTrain.Route66.Operations.Tests.Management." + suite
            if suite in ("RecoveryStoreTests", "MongoRecoveryShapeTests"):
                return "Late4dTrain.Route66.Recovery.Tests." + suite
            if suite in ("SqlServerSagaIdentityTests", "MongoDbSagaStoreIndexTests") or suite.endswith("SagaStateStoreTests"):
                return "Late4dTrain.Route66.Sagas.Tests." + suite
            if suite in ("MongoDbOutboxTests", "RelationalProducerTests"):
                return "Late4dTrain.Route66.Outbox.Tests." + suite
            if suite in ("RelationalInboxTests", "MongoDbInboxTests", "PostgreSqlSerializerTests"):
                return "Late4dTrain.Route66.Inbox.Tests." + suite
            if suite == "EntityFrameworkProducerTests":
                return "Late4dTrain.Route66.Outbox.EntityFrameworkCore.Tests." + suite
            return "Example." + suite + ", Assembly"

        with tempfile.TemporaryDirectory() as directory:
            definitions = "".join(
                f'<UnitTest id="{i}"><TestMethod className="{class_name(name)}" '
                f'name="{name.partition("/")[2]}"/></UnitTest>'
                for i, name in enumerate(classes)
            )
            results = "".join(
                f'<UnitTestResult testId="{i}" outcome="{outcome}" testName="{classes[i]}"/>'
                for i, outcome in enumerate(outcomes)
            )
            Path(directory, "results.trx").write_text(
                f'<TestRun xmlns="urn:test"><TestDefinitions>{definitions}</TestDefinitions><Results>{results}</Results></TestRun>',
                encoding="utf-8",
            )
            return subprocess.run([sys.executable, str(SCRIPT), directory, *args], capture_output=True, text=True)

    def test_all_classes_pass(self):
        self.assertEqual(0, self.check_results(["Passed"] * len(CLASSES)).returncode)

    def test_missing_class_fails(self):
        self.assertNotEqual(0, self.check_results(["Passed"] * 2).returncode)

    def test_skipped_class_fails(self):
        self.assertNotEqual(0, self.check_results(["Passed", "NotExecuted", "Passed", "Passed"]).returncode)

    def test_integration_checks_azurite_and_only_enabled_sql_engines(self):
        args = ("--integration", "--azurite")
        outcomes = ["NotExecuted" if "SQLSERVER" in name or "SqlServer" in name else "Passed" for name in SERVICES]
        self.assertEqual(0, self.check_results(outcomes, SERVICES, *args).returncode)
        failed = self.check_results(outcomes, SERVICES, *args, "--sql-server")
        self.assertNotEqual(0, failed.returncode)
        self.assertIn("RelationalInboxTests/SQLSERVER", failed.stderr)
        outcomes[SERVICES.index("MongoDbOutboxTests")] = "NotExecuted"
        self.assertNotEqual(0, self.check_results(outcomes, SERVICES, *args).returncode)

    def test_integration_requires_service_bus_by_default(self):
        outcomes = ["Passed"] * len(SERVICES)
        failed = self.check_results(outcomes, SERVICES, "--integration")
        self.assertNotEqual(0, failed.returncode)
        self.assertIn("ServiceBusNamespaceTests", failed.stderr)
        classes = (*SERVICES, LOCK_LOSS, BUS_BATCH, *SERVICE_BUS_IMPORTS)
        passed = self.check_results(["Passed"] * len(classes), classes, "--integration", "--sql-server")
        self.assertEqual(0, passed.returncode, passed.stderr)

    def test_recovery_requires_each_live_provider_and_dead_letter_source(self):
        for dropped in (*SERVICE_BUS_IMPORTS, *RABBITMQ_IMPORTS, *RECOVERY_STORES, *RELIABILITY):
            with self.subTest(dropped=dropped):
                classes = [name for name in (*SERVICES, LOCK_LOSS, BUS_BATCH, *SERVICE_BUS_IMPORTS) if name != dropped]
                failed = self.check_results(["Passed"] * len(classes), classes, "--integration", "--sql-server")
                self.assertNotEqual(0, failed.returncode)
                self.assertIn(dropped.partition("(")[0], failed.stderr)

    def test_other_mongodb_cases_cannot_mask_missing_owner_checks(self):
        for dropped in MONGO_OWNERSHIP:
            with self.subTest(dropped=dropped):
                classes = [name for name in SERVICES if name != dropped]
                failed = self.check_results(["Passed"] * len(classes), classes, "--integration", "--azurite")
                self.assertNotEqual(0, failed.returncode)
                self.assertIn(dropped, failed.stderr)

    def test_other_providers_cannot_mask_missing_producer_scenarios(self):
        dropped = [MONGO_PRODUCERS[0], RELATIONAL_PRODUCERS[0] + "(ROUTE66_SQLSERVER)",
                   RELATIONAL_PRODUCERS[-1] + "(ROUTE66_POSTGRESQL)"]
        classes = [name for name in SERVICES if name not in dropped]
        failed = self.check_results(["Passed"] * len(classes), classes, "--integration", "--azurite", "--sql-server")
        self.assertNotEqual(0, failed.returncode)
        self.assertIn(MONGO_PRODUCERS[0], failed.stderr)
        self.assertIn(RELATIONAL_PRODUCERS[0] + "/SQLSERVER", failed.stderr)
        self.assertIn(RELATIONAL_PRODUCERS[-1] + "/POSTGRESQL", failed.stderr)

    def test_other_passing_broker_methods_cannot_mask_missing_delivery_safeguards(self):
        for scenario in (LOCK_LOSS, BUS_BATCH, *RABBITMQ_SCENARIOS):
            with self.subTest(scenario=scenario):
                classes = [name for name in (*SERVICES, LOCK_LOSS, BUS_BATCH, *SERVICE_BUS_IMPORTS) if name != scenario]
                classes.append(scenario.partition("/")[0] + "/OtherTest")
                failed = self.check_results(["Passed"] * len(classes), classes, "--integration")
                self.assertNotEqual(0, failed.returncode)
                self.assertIn(scenario, failed.stderr)

    def test_a_skipped_variant_fails_even_if_another_variant_passed(self):
        scenario = RABBITMQ_SCENARIOS[0]
        failed = self.check_results(["Passed"] * len(SERVICES) + ["NotExecuted"],
                                    (*SERVICES, scenario), "--integration", "--azurite")
        self.assertNotEqual(0, failed.returncode)
        self.assertIn(scenario, failed.stderr)

    def test_missing_serializer_variant_fails_without_losing_the_whole_suite(self):
        # A real TRX contains theory cases, with no extra bare class result.
        cases = [name for name in SERVICES if name != "PostgreSqlSerializerTests"]
        passed = self.check_results(["Passed"] * len(cases), cases, "--integration", "--azurite")
        self.assertEqual(0, passed.returncode, passed.stderr)
        cases.remove(SERIALIZER_CASES[3])
        failed = self.check_results(["Passed"] * len(cases), cases, "--integration", "--azurite")
        self.assertNotEqual(0, failed.returncode)
        self.assertIn("/outbox-command", failed.stderr)

    def test_sql_server_requires_every_live_identity_scenario(self):
        for scenario in SAGA_IDENTITY_SCENARIOS:
            with self.subTest(scenario=scenario):
                classes = [name for name in SERVICES if name != scenario]
                classes.append("SagaProviderOptionsTests")
                failed = self.check_results(["Passed"] * len(classes), classes, "--integration", "--azurite", "--sql-server")
                self.assertNotEqual(0, failed.returncode)
                self.assertIn(scenario, failed.stderr)

    def test_broker_setup_and_logging_are_required(self):
        classes = [name for name in SERVICES if name not in BROKER_SUITES]
        failed = self.check_results(["Passed"] * len(classes), classes, "--integration", "--azurite")
        self.assertNotEqual(0, failed.returncode)
        for name in BROKER_SUITES:
            self.assertIn(name, failed.stderr)

    def test_passing_component_method_cannot_mask_missing_or_skipped_integration_method(self):
        for method in MIXED:
            for skipped in (False, True):
                with self.subTest(method=method, skipped=skipped):
                    classes = [name for name in SERVICES if name != method]
                    classes.append(method.partition("/")[0] + "/ComponentMethod")
                    outcomes = ["Passed"] * len(classes)
                    if skipped:
                        classes.append(method)
                        outcomes.append("NotExecuted")
                    failed = self.check_results(outcomes, classes, "--integration", "--azurite")
                    self.assertNotEqual(0, failed.returncode)
                    self.assertIn(method, failed.stderr)


class LocalInventoryTests(unittest.TestCase):
    since = "2026-01-01T10:00:00Z"
    trx = """<TestRun xmlns="urn:test">
      <Times start="2026-01-01T10:01:00Z" finish="2026-01-01T10:02:00Z"/>
      <TestDefinitions><UnitTest id="a" storage="bin/One.Tests.dll">
        <TestMethod className="Example" name="Theory"/></UnitTest></TestDefinitions>
      <Results><UnitTestResult executionId="e1" testId="a" outcome="Passed"
        startTime="2026-01-01T10:01:01Z" endTime="2026-01-01T10:01:02Z"/>
      <UnitTestResult executionId="e2" testId="a" outcome="Passed"
        startTime="2026-01-01T10:01:02Z" endTime="2026-01-01T10:01:03Z"/></Results>
      <ResultSummary outcome="Completed"><Counters passed="2" executed="2" total="2"
        failed="0" notExecuted="0" timeout="0" error="0" aborted="0"/></ResultSummary></TestRun>"""

    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.folder = Path(directory.name)
        self.file = self.folder / "test.trx"
        self.file.write_text(self.trx)

    def read(self, *names):
        return local_results.validate(self.folder, local_results.utc(self.since), set(names))

    def test_all_theory_executions_belong_to_exactly_one_assembly(self):
        self.assertEqual(2, self.read("one.tests.dll")["one.tests.dll"]["passed"])
        with self.assertRaises(ValueError):
            self.read("one.tests.dll", "two.tests.dll")
        (self.folder / "copy.trx").write_text(self.trx)
        with self.assertRaises(ValueError):
            self.read("one.tests.dll")

    def test_live_inventory_rejects_untrusted_files_documents_and_cross_assembly_results(self):
        def read():
            return local_results.validate(self.folder, local_results.utc(self.since), {"one.tests.dll"}, live=True)

        good = self.trx.replace('className="Example"', 'className="One.Tests.Theory"')
        for invalid in (self.trx, "<!DOCTYPE TestRun>" + good, good.replace("Passed", "NotExecuted", 1),
                        good.replace("10:01", "09:59"), good.replace("One.Tests.dll", "Other.Tests.dll")):
            self.file.write_text(invalid)
            with self.assertRaises(ValueError):
                read()
        self.file.write_text(good)
        self.assertEqual(2, read()["one.tests.dll"]["passed"])
        self.file.unlink()
        self.file.mkdir()
        with self.assertRaises(ValueError):
            read()
        self.file.rmdir()
        with self.file.open("wb") as output:
            output.truncate(8 * 1024 * 1024 + 1)
        with self.assertRaises(ValueError):
            read()

    def test_rejects_old_skipped_failed_or_unaccounted_results_even_with_green_counters(self):
        for old, new in (("10:01", "09:59"), ("10:02", "09:59"), ("Completed", "Aborted"),
                         ("Passed", "NotExecuted"), ("Passed", "Failed"), ("e2", "e1"),
                         ("10:01:01", "10:00:01"), ("10:01:03", "10:03:00"), ("10:01:01", "10:01:03"),
                         ('name="Theory"', 'name=""'), ('passed="2"', 'passed="3"'), ('testId="a"', 'testId="b"')):
            self.file.write_text(self.trx.replace(old, new, 1))
            with self.subTest(old=old, new=new), self.assertRaises(ValueError):
                self.read("one.tests.dll")

    def test_extra_integration_rows_cannot_replace_missing_component_theory_rows(self):
        for name in ("components", "full"):
            (self.folder / name).mkdir()
        (self.folder / "components/a.trx").write_text(self.trx)

        def inventory(name):
            return local_results.validate(self.folder / name, local_results.utc(self.since), {"one.tests.dll"})

        components = inventory("components")
        path = self.folder / "full/a.trx"
        path.write_text(self.trx)
        full = inventory("full")
        self.assertEqual(0, local_results.integration_count(self.folder, components, full))
        path.write_text(self.trx.replace('</TestDefinitions>', '<UnitTest id="b" storage="bin/One.Tests.dll">'
                                         '<TestMethod className="Example" name="Extra"/></UnitTest></TestDefinitions>')
                        .replace('executionId="e2" testId="a"', 'executionId="e2" testId="b"'))
        with self.assertRaisesRegex(ValueError, "changed"):
            local_results.integration_count(self.folder, components, full)
        with self.assertRaisesRegex(ValueError, "omitted"):
            local_results.integration_count(self.folder, components, inventory("full"))

    def missing_checks(self, suite, method, marker="", *, live=False):
        fixture = self.trx.replace('className="Example"', f'className="Late4dTrain.Route66.{suite}"')
        fixture = fixture.replace('name="Theory"', f'name="{method}"')
        assembly = ("Late4dTrain.Route66." + suite.rsplit(".", 1)[0] + ".dll") if live else "One.Tests.dll"
        fixture = fixture.replace("One.Tests.dll", assembly)
        self.file.write_text(fixture.replace('testId="a"', f'testId="a" testName="{marker}"'))
        argv = [str(SCRIPT), str(self.folder), "--live-since" if live else "--local-since", self.since,
                "--integration", "--sql-server"]
        with (patch.object(sys, "argv", argv), patch.object(local_results, "assemblies", return_value={assembly.lower()}),
              contextlib.redirect_stderr(io.StringIO()) as errors, self.assertRaises(SystemExit)):
            runpy.run_path(str(SCRIPT), run_name="__main__")
        return errors.getvalue()

    def test_live_partitions_reject_wrong_provider_and_keep_complementary_requirements(self):
        def missing(partition, suite):
            fixture = self.trx.replace('className="Example"', f'className="Late4dTrain.Route66.{suite}"')
            self.file.write_text(fixture)
            argv = [str(SCRIPT), str(self.folder), "--live-since", self.since,
                    "--integration", "--sql-server", "--partition", partition]
            with (patch.object(sys, "argv", argv), patch.object(local_results, "validate", return_value={}),
                  contextlib.redirect_stderr(io.StringIO()) as errors, self.assertRaises(SystemExit) as failure):
                runpy.run_path(str(SCRIPT), run_name="__main__")
            return errors.getvalue() + str(failure.exception)

        tables = "Sagas.Tests.AzureTableSagaStateStoreTests"
        sql = "Sagas.Tests.SqlServerSagaStateStoreTests"
        native = missing("native", tables)
        provider = missing("aci", sql)
        self.assertIn("ServiceBusIdentityTests/", native)
        self.assertIn("AzureTableSagaStateStoreTests/", native)
        self.assertNotIn("SqlServerSagaStateStoreTests", native)
        self.assertIn("SqlServerSagaStateStoreTests", provider)
        self.assertIn("RabbitMqBrokerTests", provider)
        self.assertNotIn("AzureTableSagaStateStoreTests", provider)
        self.assertNotIn("ServiceBusIdentityTests", provider)
        self.assertIn("wrong live partition", missing("native", sql))
        self.assertIn("wrong live partition", missing("aci", tables))

    def test_setup_requires_a_single_fresh_success_from_the_exact_identity_scenario(self):
        from run_live_tests import MANAGEMENT, verify_stage
        suite, method = MANAGEMENT.rsplit(".", 1)
        fixture = self.trx.replace("Example", suite).replace("Theory", method).replace(
            "One.Tests.dll", "Late4dTrain.Route66.AzureServiceBus.Tests.dll")
        self.file.write_text(fixture)
        with self.assertRaises(ValueError):
            verify_stage("management", self.folder, self.since)
        one = fixture[:fixture.index('<UnitTestResult executionId="e2"')] + fixture[fixture.index("</Results>"):]
        one = one.replace('="2"', '="1"')
        self.file.write_text(one)
        self.assertEqual("Service Bus setup verified.", verify_stage("management", self.folder, self.since))
        with self.assertRaises(ValueError):
            verify_stage("management", self.folder, "2026-01-01T10:02:01Z")
        self.file.write_text(one.replace(method, "DifferentMethod"))
        with self.assertRaises(ValueError):
            verify_stage("management", self.folder, self.since)

    def test_live_full_requires_the_delivery_identity_check(self):
        suite = "AzureServiceBus.Tests.ServiceBusIdentityTests"
        scenario = "NamespaceSetupIsIsolatedFromDelivery"
        self.assertIn(scenario, self.missing_checks(suite, "DifferentMethod", live=True))
        self.assertNotIn(scenario, self.missing_checks(suite, scenario, live=True))

    def test_live_mode_requires_every_namespace_query_variant_and_forbids_reduced_runs(self):
        method = "Query_ToAnotherApplication_IsAnsweredOnTheAskersSessionOfItsAnswerQueue"
        errors = self.missing_checks("AzureServiceBus.Tests.ServiceBusNamespaceTests", method,
                                     "restricted: False", live=True)
        self.assertNotIn(method + "/restricted-False", errors)
        self.assertIn(method + "/restricted-True", errors)
        for args in ([], ["--integration"], ["--integration", "--sql-server", "--azurite"],
                     ["--integration", "--sql-server", "--local-since", self.since],
                     ["--integration", "--sql-server", "--evidence", str(self.folder / "unsafe.json")]):
            result = subprocess.run([sys.executable, "-B", str(SCRIPT), self.folder, "--live-since",
                                     self.since, *args], capture_output=True)
            self.assertEqual(2, result.returncode)

    def test_local_mode_requires_namespace_provisioning_and_session_query_outcomes(self):
        suite = "AzureServiceBus.Tests.ServiceBusNamespaceTests"
        provision = "EnsureCreated_CreatesEntitiesThatCarryTheApplicationsMessages_AndFiltersTheSubscriptionByType"
        failure = "Query_WhoseHandlerThrows_FailsWithQueryFailedException"
        for present, missing in ((provision, failure), (failure, provision)):
            errors = self.missing_checks(suite, present)
            self.assertNotIn("ServiceBusNamespaceTests/" + present, errors)
            self.assertIn("ServiceBusNamespaceTests/" + missing, errors)

    def test_live_mode_requires_both_table_schema_paths_and_each_contract_method(self):
        for suite, first, second in (
            ("AzureTableSagaStoreSchemaTests",
             "EnsureCreatedAsync_WhereNothingExistsYet_CreatesEverythingTheStoreNeeds",
             "EnsureCreatedAsync_WhenEverythingExists_LeavesItAndItsDataAlone"),
            ("AzureTableSagaStateStoreTests",
             "FindPendingKeysAsync_SkipsAnUnpairedSurrogateAndKeepsMatchingReceipts",
             "FindPendingKeysAsync_RequiresMatchingTerminalReceiptsAcrossPages"),
        ):
            for present, missing in ((first, second), (second, first)):
                with self.subTest(suite=suite, missing=missing):
                    errors = self.missing_checks("Sagas.Tests." + suite, present, live=True)
                    self.assertNotIn(suite + "/" + present, errors)
                    self.assertIn(suite + "/" + missing, errors)

    def test_duplicate_table_rows_cannot_replace_other_identity_and_version_variants(self):
        for method, variants in (
            ("ExactIdentityDistinguishesSimilarNamesAndKeys", {
                "case": "first: &quot;A&quot;, second: &quot;a&quot;",
                "trailing-space": "first: &quot;a&quot;, second: &quot;a &quot;",
                "normalization": "first: &quot;&#xe9;&quot;, second: &quot;e&#x301;&quot;",
                "escaping": "first: &quot;/#?%&quot;, second: &quot;%2F#?%&quot;",
            }),
            ("InvalidVersionsNeverBypassConcurrency", {
                "update/wildcard": "delete: False, version: &quot;*&quot;",
                "update/empty": "delete: False, version: &quot;&quot;",
                "delete/wildcard": "delete: True, version: &quot;*&quot;",
                "delete/empty": "delete: True, version: &quot;&quot;",
            }),
        ):
            for present, marker in variants.items():
                with self.subTest(method=method, present=present):
                    errors = self.missing_checks("Sagas.Tests.AzureTableSagaStateStoreTests", method, marker, live=True)
                    self.assertNotIn(method + "/" + present, errors)
                    for missing in variants.keys() - {present}:
                        self.assertIn(method + "/" + missing, errors)

    def test_duplicate_rows_cannot_substitute_for_missing_variations(self):
        for suite, method, marker, seen, missing in (
            ("AzureServiceBus.Tests.ServiceBusNamespaceTests",
             "Query_ToAnotherApplication_IsAnsweredOnTheAskersSessionOfItsAnswerQueue",
             "restricted: False", "restricted-False", "restricted-True"),
            ("Operations.Tests.Management.IncidentTests", "ConcurrentRepairsCanPersistOnlyOneDecision",
             "identical: True", "identical-True", "identical-False"),
            ("Operations.Tests.Management.HttpTests", "HostAndEndpointPoliciesProtectTheSingleItemCommand",
             "mode: &quot;wrong-owner&quot;", "wrong-owner", "anonymous"),
            ("RabbitMq.Tests.RabbitMqBrokerTests", "ARequiredEventReachesEveryMatchingQueue",
             "queues: 1, alternate: True", "queues-1/alternate-True", "queues-1/alternate-False"),
        ):
            with self.subTest(method=method):
                errors = self.missing_checks(suite, method, marker)
                self.assertNotIn(method + "/" + seen, errors)
                self.assertIn(method + "/" + missing, errors)

    def test_strict_mode_refuses_reduced_coverage_and_never_emits_success_evidence(self):
        evidence = self.folder / "local.json"
        for args in ([], ["--integration"], ["--integration", "--sql-server", "--azurite"],
                     ["--integration", "--sql-server"]):
            result = subprocess.run([sys.executable, "-B", str(SCRIPT), self.folder, "--local-since",
                                     self.since, "--evidence", evidence, *args], capture_output=True)
            self.assertNotEqual(0, result.returncode)
            self.assertFalse(evidence.exists())


if __name__ == "__main__":
    unittest.main()
