"""Check Azure test results, or all enabled services in an integration workflow run."""

import argparse
import json
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("directory", type=Path)
parser.add_argument("--integration", action="store_true", help="also check database and RabbitMQ tests")
parser.add_argument("--azurite", action="store_true", help="check Tables without requiring Service Bus")
parser.add_argument("--sql-server", action="store_true", help="require SQL Server tests")
runs = parser.add_mutually_exclusive_group()
runs.add_argument("--local-since", help="require a complete local certification run begun after this UTC timestamp")
runs.add_argument("--live-since", help="require a complete isolated run after the launcher's live endpoint checks")
parser.add_argument("--evidence", type=Path, help="write sanitised local coverage and hashes to a new file")
parser.add_argument("--partition", choices=("native", "aci"))
options = parser.parse_args()
if options.partition and not options.live_since:
    parser.error("Only live runs can use partitions")
if options.evidence and not options.local_since:
    parser.error("--evidence requires --local-since")
strict = options.local_since is not None or options.live_since is not None
if strict:
    if not options.integration or not options.sql_server or options.azurite:
        parser.error("full certification requires --integration --sql-server without --azurite")
    import local_results
    try:
        since = options.live_since if options.live_since is not None else options.local_since
        expected = local_results.assemblies()
        if options.partition == "native":
            expected = {"late4dtrain.route66.azureservicebus.tests.dll", "late4dtrain.route66.sagas.tests.dll"}
        elif options.partition == "aci":
            expected.remove("late4dtrain.route66.azureservicebus.tests.dll")
        inventory = local_results.validate(options.directory, local_results.utc(since), expected,
                                           live=options.live_since is not None)
    except (ValueError, OSError, LookupError, OverflowError, ET.ParseError) as error:
        sys.exit(f"Invalid certification results ({type(error).__name__})")

required = {
    "AzureTableSagaStateStoreTests": [],
    "AzureTableSagaStoreSchemaTests": [],
}
# A passing class alone cannot establish that its delivery safeguards were exercised.
# Keep the class-wide outcome check as well, including every parameterised case.
scenarios = {}
if options.live_since:
    scenarios["Late4dTrain.Route66.AzureServiceBus.Tests.ServiceBusIdentityTests"] = (
        "NamespaceSetupIsIsolatedFromDelivery",
    )
if not options.azurite:
    required["ServiceBusNamespaceTests"] = []
    scenarios["Late4dTrain.Route66.AzureServiceBus.Tests.ServiceBusNamespaceTests"] = (
        "ExpiredLock_FailsCompletionAfterTheCallbackReturns",
        "BatchedCommandsReachTheirQueueWithTheirOriginalIds",
    )
if options.integration:
    scenarios["Late4dTrain.Route66.RabbitMq.Tests.RabbitMqEndpointBrokerTests"] = (
        "NamedSubscribersReceiveIndependentCopiesAcrossVersions",
    )
    scenarios["Late4dTrain.Route66.RabbitMq.Tests.RabbitMqRecoveryBrokerTests"] = (
        "DeadLettersAreImportedOnlyAfterDurableHandoff",
        "TransientEventIsAcknowledgedThenRetriedByAFreshWorkerWithoutRepublishing",
    )
    scenarios["Late4dTrain.Route66.Recovery.Tests.MongoRecoveryShapeTests"] = (
        "ArrayFieldsCannotBlockScansOrAllowClaimsOrPurges",
    )
    if not options.azurite:
        scenarios["Late4dTrain.Route66.AzureServiceBus.Tests.ServiceBusEndpointNamespaceTests"] = (
            "NamedSessionSubscribersReceiveOnlyMatchingVersionsInOrder",
        )
        scenarios["Late4dTrain.Route66.AzureServiceBus.Tests.ServiceBusRecoveryNamespaceTests"] = (
            "DeadLettersAreImportedOnlyAfterDurableHandoff",
        )
    for provider in ("AzureTable", "MongoDb", "PostgreSql"):
        scenarios[f"Late4dTrain.Route66.Sagas.Tests.{provider}SagaStateStoreTests"] = (
            "Deadline_QuarantineAndResumeFenceCompetingWorkers",
            "ReadPageAsync_PreservesExclusiveProgressAndScope",
            "FindMaintenanceKeysAsync_ProtectsOrderAndExpiryAcrossWrites",
            "Replay_PreservesIdentityWhenThePublishingClassIsRenamed",
        )
    scenarios["Late4dTrain.Route66.Sagas.Tests.AzureTableSagaStateStoreTests"] += (
        "ReadPageAsync_AliasesCannotSkipCanonicalRows",
        "ADeadlineExceedingTheHistoryLimitCannotAdvanceTheEntity",
    )
    # These classes also contain component tests. Only their integration methods count.
    scenarios["Late4dTrain.Route66.RabbitMq.Tests.RabbitMqTelemetryTests"] = (
        "SendingAndReceiving_ThroughTheBroker_IsOneTrace",
    )
    scenarios["Late4dTrain.Route66.Sagas.Tests.MongoDbSagaStoreIndexTests"] = (
        "ReadPageAsync_SkipsDocumentsThatCannotBeLoaded",
        "TheResendersQuery_ReadsTheUnsentIndexInsteadOfScanningTheCollection",
        "PendingLookup_SkipsAnArrayContainingAStringAndFindsTheMatchingBatch",
    )
    scenarios["Late4dTrain.Route66.Inbox.Tests.MongoDbInboxTests"] = (
        "MalformedReceiptsDoNotDistortExpiryOrBlockCleanup",
    )
    scenarios["Late4dTrain.Route66.Inbox.Tests.PostgreSqlSerializerTests"] = (
        "OrdinaryDeliveryChecksItsReceiptAndReleasesTheConnectionBeforeDecoding",
        "MixedDeliverySharesOneConnectionWithTheSerializerAndSkipsReadingCommittedDuplicates",
    )
    scenarios["Late4dTrain.Route66.Outbox.Tests.MongoDbOutboxTests"] = (
        "AnArrayOwnerCannotBeObservedClaimedOrPurgedAsAnIndividualOwner",
        "BorrowedProducer_StagesWithoutOwningTheSession",
        "ProducerSchedules_RetainTheLedgerUntilTheLastChildFinishes",
        "ProducerReservations_RequireAnActiveTransactionOnTheConfiguredClient",
        "ScheduledHandlerWork_FencesExpiredLeasesAndCannotBeCancelledAfterDeferral",
        "IncompleteReceiptsCannotBeClaimedOrPurged",
        "InvalidRecoveryFieldsDoNotBlockHealthyClaimsOrQuarantinePages",
        "TwoReplicasReadTheSameDueWorkWithoutClaimingIt",
        "SavedEventsUpgradeOnlyThroughRegisteredOutgoingMigrations",
        "QuarantineAndResumePreserveTheFailedCursorAndScheduledChild",
    )
    scenarios["Late4dTrain.Route66.RabbitMq.Tests.RabbitMqProducerBrokerTests"] = (
        "ConfirmationBeforeCheckpoint_ReplaysTheSameIdAndProtectsTheConsumer",
    )
    scenarios["Late4dTrain.Route66.RabbitMq.Tests.RabbitMqBrokerTests"] = (
        "AnUnboundExchangeReturnsARequiredEvent",
        "ARequiredEventReachesEveryMatchingQueue",
        "ACommittedReturnedEventIsRetriedAfterItsBindingIsRestored",
        "PooledBatchesStopAtMandatoryReturnsAndRecoverAfterBinding",
    )
    scenarios["Late4dTrain.Route66.RabbitMq.Tests.RabbitMqReceiveBrokerTests"] = (
        "BrokerCancellation_ReattachesOneConsumerToTheRestoredQueue",
        "ChannelShutdown_ReattachesOneConsumerToTheExistingQueue",
    )
    scenarios["Late4dTrain.Route66.RabbitMq.Tests.RabbitMqQueryBrokerTests"] = (
        "RemovedReplyQueue_DoesNotRedeliverOrBlockTheNextQuery",
    )
    for name in ("RabbitMqBrokerTests", "RabbitMqReceiveBrokerTests", "RabbitMqQueryBrokerTests",
                 "RabbitMqEntityCreationBrokerTests", "RabbitMqLoggingBrokerTests", "RabbitMqProducerBrokerTests",
                 "MongoDbSagaStateStoreTests", "MongoDbSagaStoreSchemaTests", "MongoDbInboxTests", "MongoDbOutboxTests",
                 "MongoDbOutboxConcurrencyTests",
                 "PostgreSqlReceiptTests", "PostgreSqlNestedDeliveryTests", "PostgreSqlSagaStateStoreTests",
                 "PostgreSqlSagaStoreSchemaTests", "PostgreSqlSerializerTests"):
        required[name] = []
if options.sql_server:
    scenarios["Late4dTrain.Route66.Sagas.Tests.SqlServerSagaStateStoreTests"] = (
        "Deadline_QuarantineAndResumeFenceCompetingWorkers",
        "ReadPageAsync_PreservesExclusiveProgressAndScope",
        "FindMaintenanceKeysAsync_ProtectsOrderAndExpiryAcrossWrites",
        "Replay_PreservesIdentityWhenThePublishingClassIsRenamed",
    )
    scenarios["Late4dTrain.Route66.Sagas.Tests.SqlServerSagaIdentityTests"] = (
        "ReadPageAsync_SkipsIncompleteUtf16Identities",
        "ExactKeysSeparateNamesAndKeysAfterRepeatedCreation",
        "AChangedIndexCannotTurnAConflictIntoAnApparentlySuccessfulInsert",
        "PendingMessagesKeepExactKeysAcrossStoreRestart",
    )
    required["SqlServerSagaWriteTests"] = []
    required["SqlServerSagaIdentityTests"] = []
    required["SqlServerReceiptTests"] = []
    required["SqlServerSagaStateStoreTests"] = []
    required["SqlServerSagaStoreSchemaTests"] = []

# Both engines use the same test methods with the variable name as the theory argument.
# Use only the name's prefix since xUnit truncates long argument values in display names.
relational = ("RelationalInboxTests", "RelationalOutboxTests", "RelationalProducerTests", "EntityFrameworkProducerTests")
scenarios["Late4dTrain.Route66.Inbox.Tests.RelationalInboxTests"] = (
    "IndependentEndpointsDeferGapsWithoutRepeatingProjectionEffects",
)
scenarios["Late4dTrain.Route66.Outbox.Tests.RelationalProducerTests"] = (
    "TwoReplicasReadTheSameDueWorkWithoutClaimingIt",
    "SavedEventsUpgradeOnlyThroughRegisteredOutgoingMigrations",
    "BorrowedTransactionsLeaveCommitAndRollbackToTheCaller",
    "InactiveOrUnrelatedTransactionsCannotReserveAnOperation",
    "OwnedOperationsReserveOnceAndRetainSchedulesUntilCancellation",
    "RepeatedInitializationPreservesPendingBatchesAndSchedules",
    "RejectedCancellationLeavesDueWorkClaimableBeforeTheCallerCommits",
    "QuarantineAndResumePreserveTheFailedCursorAndScheduledChild",
    "ScheduledChildrenFenceStaleLeasesAndProtectTheirParent",
)
scenarios["Late4dTrain.Route66.Outbox.EntityFrameworkCore.Tests.EntityFrameworkProducerTests"] = (
    "RetryingTheWholeTransactionCommitsOneOrderAndOneBatch",
)
engines = [engine for engine, enabled in (("POSTGRESQL", options.integration), ("SQLSERVER", options.sql_server)) if enabled]
suffixes = ["/" + engine for engine in engines]
scenarios["Late4dTrain.Route66.Recovery.Tests.RecoveryStoreTests"] = (
    "HandoffSurvivesRestartAndOnlyTheCurrentLeaseCanFinish",
    "EndpointPagingUsesTheScopedStoreIndex",
)
scenarios["Late4dTrain.Route66.Operations.Tests.Management.IncidentTests"] = (
    "AuthorizedResumeSurvivesRestartAndPreservesEndpointIsolation",
)
variants = {suite: [("ROUTE66_" + engine, "/" + engine) for engine in engines] for suite in relational}
variants["RecoveryStoreTests"] = [("ROUTE66_" + engine, "/" + engine)
                                  for engine in engines + (["MONGODB"] if options.integration else [])]
variants["IncidentTests"] = variants["RecoveryStoreTests"]
if strict:
    # Require all variants in both complete runs. Keep provider-only filters unchanged.
    full_cases = {
        "AzureServiceBus.Tests.ServiceBusNamespaceTests": (
            "EnsureCreated_CreatesEntitiesThatCarryTheApplicationsMessages_AndFiltersTheSubscriptionByType",
            "Query_ToAnotherApplication_IsAnsweredOnTheAskersSessionOfItsAnswerQueue",
            "Query_WhoseHandlerThrows_FailsWithQueryFailedException",
        ),
        # Require every Tables contract beyond the smaller set used by partial integration runs.
        "Sagas.Tests.AzureTableSagaStoreSchemaTests": (
            "EnsureCreatedAsync_WhereNothingExistsYet_CreatesEverythingTheStoreNeeds",
            "EnsureCreatedAsync_WhenEverythingExists_LeavesItAndItsDataAlone",
        ),
        "Sagas.Tests.AzureTableSagaStateStoreTests": (
            "ExactIdentityDistinguishesSimilarNamesAndKeys",
            "InvalidVersionsNeverBypassConcurrency",
            "FindAsync_WhenNothingIsStored_ReturnsNull",
            "InsertAsync_ThenFindAsync_ReturnsTheStateWithAVersion",
            "InsertAsync_WhenTheSagaAlreadyExists_ThrowsAConflictAndKeepsTheFirstState",
            "UpdateAsync_WithTheVersionThatWasLoaded_StoresTheNewStateWithANewVersion",
            "UpdateAsync_WithAStaleVersion_ThrowsAConflictAndKeepsTheNewerState",
            "UpdateAsync_WhenTheSagaWasDeleted_ThrowsAConflict",
            "UpdateAsync_WhenTheSagaWasReplacedUnderTheSameKey_ThrowsAConflictAndKeepsTheReplacement",
            "UpdateAsync_WhenBothTheOriginalAndReplacementWereUpdatedOnce_RejectsTheOriginalVersion",
            "DeleteAsync_WithTheVersionThatWasLoaded_RemovesTheSaga",
            "DeleteAsync_WithAStaleVersion_ThrowsAConflictAndKeepsTheSaga",
            "DeleteAsync_WhenTheSagaWasAlreadyDeleted_ThrowsAConflict",
            "DeleteAsync_WhenTheSagaWasReplacedUnderTheSameKey_ThrowsAConflictAndKeepsTheReplacement",
            "InsertAsync_WithTheLongestNameAndKeyEveryStoreHolds_StoresThemWhole",
            "InsertAsync_ReturnsTheVersionFindAsyncThenReports",
            "UpdateAsync_ReturnsTheNewVersion_WhichTheNextUpdateCanUse",
            "UpdateAsync_WithStateUnsentMessagesAndHandledMessageIds_ReadsAllThreeBack",
            "InsertAsync_ForAFinishedSagaWithUnsentMessages_StoresThemWithoutState",
            "FindWithUnsentMessagesAsync_FindsSagasWithUnsentMessagesChangedBeforeTheCutOff",
            "FindWithUnsentMessagesAsync_LeavesOutSagasChangedSinceTheCutOff",
            "FindWithUnsentMessagesAsync_FiltersByRegisteredNameBeforeTakingThePage",
            "FindWithUnsentMessagesAsync_LimitsTheNumberOfMatchingSagas",
            "FindWithUnsentMessagesAsync_FindsRegisteredNamesBeyondProviderParameterLimits",
            "FindWithUnsentMessagesAsync_WithNoRegisteredNames_ReturnsNothing",
            "FindPendingKeysAsync_RequiresTheExactSagaNameAndReceipt",
            "FindPendingKeysAsync_KeepsEquivalentJsonEncodings",
            "FindPendingKeysAsync_WithACancelledToken_CancelsTheLookup",
            "FindAsync_ForAnotherSagaNameWithTheSameKey_FindsNothing",
            "FindPendingKeysAsync_IgnoresTheMessageBodyAndLaterDeliveries",
            "FindPendingKeysAsync_SkipsAnUnpairedSurrogateAndKeepsMatchingReceipts",
            "FindPendingKeysAsync_RequiresMatchingTerminalReceiptsAcrossPages",
        ),
        "Operations.Tests.Management.HttpTests": (
            "HostAndEndpointPoliciesProtectTheSingleItemCommand",
            "AcceptedResponseLinksToStatusAndNeverClaimsDelivery",
            "AnUnavailableIndexCannotLeakScopeOrDisableAnotherEndpoint",
        ),
        "Operations.Tests.Management.AuthorizationTests": (
            "RequestsCannotChangeAnotherEndpointOrStaleWork",
            "EvenAnAuthorisedInspectorCannotReuseACursorOutsideItsScope",
        ),
        "Operations.Tests.Management.IncidentTests": (
            "AnAmbiguousCommitIsResolvedUsingTheSavedDecision",
            "ConcurrentRepairsCanPersistOnlyOneDecision",
            "CancellationAfterTheConditionalWriteRetainsTheDecision",
        ),
        "RabbitMq.Tests.RabbitMqChannelLifecycleTests": (
            "ShutdownRetiresAStalledPublisherOnceAndWakesBlockedQueries",
            "AThrowingPoolListenerCannotLoseAChannelOrPermit",
        ),
        "Sagas.Tests.SagaDeadlineRecoveryTests": ("AFailedTimerHasAnIndependentAttemptAndAgeBudget",),
        "Sagas.Tests.SagaDurableRecoveryTests": ("ACompletionMarkerProtectsOldStartsAcrossKeyReuse",),
        "Inbox.Tests.MongoDbInboxTests": ("Purge_RespectsRetentionBatchSizeAndApplicationOwnership",),
        "Outbox.Tests.MongoDbOutboxTests": ("Purge_RespectsRetentionPageSizeAndApplicationOwnership",),
        "Inbox.Tests.RelationalInboxTests": ("PurgeHonoursTheRetentionPeriodBatchSizeAndOwnerAndAllowsRedeliveryAfterExpiry",),
        "Outbox.Tests.RelationalOutboxTests": ("PurgeHonoursTheRetentionWindowBatchSizeAndApplicationOwner",),
    }
    for case, methods in full_cases.items():
        test_class = "Late4dTrain.Route66." + case
        scenarios[test_class] = scenarios.get(test_class, ()) + methods
    for method in full_cases["Operations.Tests.Management.IncidentTests"]:
        variants["IncidentTests/" + method] = [("", "")]
    # Preserve the individual failure modes of parameterised scenarios. A
    # passing sibling row cannot establish that the other mode actually ran.
    variants["AzureTableSagaStateStoreTests/ExactIdentityDistinguishesSimilarNamesAndKeys"] = [
        (f'first: "{first}", second: "{second}"', "/" + label)
        for first, second, label in (("A", "a", "case"), ("a", "a ", "trailing-space"),
                                     ("\u00e9", "e\u0301", "normalization"), ("/#?%", "%2F#?%", "escaping"))
    ]
    variants["AzureTableSagaStateStoreTests/InvalidVersionsNeverBypassConcurrency"] = [
        (f'delete: {delete}, version: "{version}"', f"/{operation}/{label}")
        for delete, operation in ((False, "update"), (True, "delete"))
        for version, label in (("*", "wildcard"), ("", "empty"))
    ]
    for scenario, parameter in (
        ("ServiceBusNamespaceTests/Query_ToAnotherApplication_IsAnsweredOnTheAskersSessionOfItsAnswerQueue", "restricted"),
        ("IncidentTests/ConcurrentRepairsCanPersistOnlyOneDecision", "identical"),
        ("SagaDeadlineRecoveryTests/AFailedTimerHasAnIndependentAttemptAndAgeBudget", "expire"),
        ("SagaDurableRecoveryTests/ACompletionMarkerProtectsOldStartsAcrossKeyReuse", "reuse"),
        ("MongoDbOutboxTests/AnArrayOwnerCannotBeObservedClaimedOrPurgedAsAnIndividualOwner", "pending"),
        ("MongoDbOutboxTests/IncompleteReceiptsCannotBeClaimedOrPurged", "arrays"),
    ):
        variants[scenario] = [(f"{parameter}: {flag}", f"/{parameter}-{flag}") for flag in (False, True)]
    for scenario, parameter, values in (
        ("HttpTests/HostAndEndpointPoliciesProtectTheSingleItemCommand", "mode",
         ("unmapped", "inspect-only", "no-policy", "anonymous", "wrong-scope", "wrong-owner", "stale",
          "forged", "duplicate", "oversized", "empty", "bad-limit")),
        ("AuthorizationTests/RequestsCannotChangeAnotherEndpointOrStaleWork", "mode",
         ("other-owner", "other-endpoint", "anonymous", "revoked", "read-only", "stale", "missing")),
        ("AuthorizationTests/EvenAnAuthorisedInspectorCannotReuseACursorOutsideItsScope", "mode",
         ("alias", "endpoint", "owner", "tampered", "record", "short", "long")),
        ("RabbitMqChannelLifecycleTests/AThrowingPoolListenerCannotLoseAChannelOrPermit", "metric",
         ("created", "rented", "discarded", "in_use", "rental.duration")),
        ("MongoDbInboxTests/MalformedReceiptsDoNotDistortExpiryOrBlockCleanup", "field",
         ("completedAt", "owner", "id", "reservation")),
    ):
        variants[scenario] = [(f'{parameter}: "{value}"', "/" + value) for value in values]
    variants["RabbitMqBrokerTests/AnUnboundExchangeReturnsARequiredEvent"] = [
        (f"configured: {configured}, scheduled: {scheduled}", f"/configured-{configured}/scheduled-{scheduled}")
        for configured in (False, True) for scheduled in (False, True)
    ]
    variants["RabbitMqBrokerTests/ARequiredEventReachesEveryMatchingQueue"] = [
        (f"queues: {queues}, alternate: {alternate}", f"/queues-{queues}/alternate-{alternate}")
        for queues, alternate in ((1, False), (2, False), (1, True))
    ]
variants["ServiceBusRecoveryNamespaceTests"] = [("subscription: False", "/queue"), ("subscription: True", "/subscription")]
variants["RabbitMqRecoveryBrokerTests/DeadLettersAreImportedOnlyAfterDurableHandoff"] = [
    ("provision: False", "/existing"), ("provision: True", "/provisioned")
]
for method in scenarios.get("Late4dTrain.Route66.Inbox.Tests.PostgreSqlSerializerTests", ()):
    parameter = "decoratedCommand" if method.startswith("MixedDelivery") else "command"
    variants["PostgreSqlSerializerTests/" + method] = [
        (f"useOutbox: {outbox}, {parameter}: {command}", f"/{owner}-{kind}")
        for outbox, owner in ((False, "inbox"), (True, "outbox"))
        for command, kind in ((False, "event"), (True, "command"))
    ]
for suite in relational:
    for suffix in suffixes:
        required[suite + suffix] = []
for suite, methods in scenarios.items():
    name = suite.split(".")[-1]
    for method in methods:
        scenario = name + "/" + method
        for _, suffix in variants.get(scenario, variants.get(name, [("", "")])):
            required[scenario + suffix] = []

if options.partition:
    native = options.partition == "native"
    required = {key: rows for key, rows in required.items()
                if key.startswith(("ServiceBus", "AzureTable")) == native}

for path in options.directory.glob("*.trx"):
    root = ET.parse(path).getroot()
    definitions = {}
    for test in root.findall(".//{*}UnitTest"):
        method = test.find("{*}TestMethod")
        if method is not None:
            suite = method.get("className", "").split(",", 1)[0]
            if options.partition:
                cloud = suite.startswith(("Late4dTrain.Route66.AzureServiceBus.Tests.",
                                          "Late4dTrain.Route66.Sagas.Tests.AzureTable"))
                if cloud != native:
                    sys.exit("Test executed in the wrong live partition")
            name = suite.split(".")[-1]
            case = method.get("name", "").partition("(")[0]
            scenario = name + "/" + case if case in scenarios.get(suite, ()) else None
            definitions[test.get("id")] = name, scenario
    for result in root.findall(".//{*}UnitTestResult"):
        name, scenario = definitions.get(result.get("testId"), ("", None))
        # Method-specific variants must not hide the outcome from the whole-class check.
        for key in (name, scenario):
            if not key:
                continue
            cases = variants.get(key, variants.get(name, []))
            suffix = next((value for marker, value in cases if marker in result.get("testName", "")), "")
            if key + suffix in required:
                required[key + suffix].append(result.get("outcome", ""))

failed = [name for name, outcomes in required.items() if not outcomes or any(outcome != "Passed" for outcome in outcomes)]
if failed:
    print("Integration tests missing or not passed: " + ", ".join(failed), file=sys.stderr)
    sys.exit(1)
if options.evidence:
    with options.evidence.open("x", encoding="utf-8") as report:
        json.dump({"assemblies": inventory, "checks": {k: len(v) for k, v in sorted(required.items())}},
                  report, indent=2)
        report.write("\n")
if options.live_since:
    print(f"{sum(row['passed'] for row in inventory.values())} passed across {len(inventory)} assemblies, "
          f"{len(required)} required checks, 0 skipped.")
else:
    print(f"All {len(required)} required {'local' if options.local_since else 'integration'} checks passed.")
