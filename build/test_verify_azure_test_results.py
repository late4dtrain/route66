import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


SCRIPT = Path(__file__).with_name("verify_azure_test_results.py")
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


if __name__ == "__main__":
    unittest.main()
