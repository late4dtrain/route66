"""Require the SQL provider case inventory in both independent container runs."""

import re
import stat
from datetime import datetime, timezone
from itertools import product
from pathlib import Path
from xml.etree import ElementTree as ET

from local_results import assemblies, require, utc


# InlineAutoData discovers some multi-provider theories as one test. Filtering on
# the provider in DisplayName silently loses those cases. Select whole classes
# and require the exact provider rows after execution instead.
SHARED = {
    "Inbox.Tests.RelationalInboxTests": (
        "IndependentEndpointsDeferGapsWithoutRepeatingProjectionEffects",
        "ACommittedOrderIsSkippedAfterRestartButAnotherApplicationHandlesTheSameId",
        "HandlerFailureRollsBackTheOrderAndReceiptWhileInlineSendsRemainVisible",
        "CancellationAfterTheWriteRollsBackEvenWhenTheHandlerReturnsNormally",
        "ALocalRetryCommitsOnlyTheSuccessfulAttemptAndSkipsRedelivery",
        "AConcurrentDeliveryIsADuplicateOnlyIfTheFirstTransactionCommits",
        "PurgeHonoursTheRetentionPeriodBatchSizeAndOwnerAndAllowsRedeliveryAfterExpiry",
    ),
    "Outbox.Tests.RelationalOutboxTests": (
        "HandlerFailureRollsBackTheOrderReceiptAndMessagesSoTheSameDeliveryCanRetry",
        "PublicationFailureCommitsAndAnotherProviderResumesAtTheFailedMessageWithItsOriginalIdentity",
        "ConcurrentDeliveryIsADuplicateOnlyIfTheFirstTransactionCommits",
        "ReclaimingAnExpiredLeaseRetainsProgressAndFencesThePreviousWorker",
        "PurgeHonoursTheRetentionWindowBatchSizeAndApplicationOwner",
    ),
    "Outbox.Tests.RelationalProducerTests": (
        "TwoReplicasReadTheSameDueWorkWithoutClaimingIt",
        "SavedEventsUpgradeOnlyThroughRegisteredOutgoingMigrations",
        "QuarantineAndResumePreserveTheFailedCursorAndScheduledChild",
        "BorrowedTransactionsLeaveCommitAndRollbackToTheCaller",
        "InactiveOrUnrelatedTransactionsCannotReserveAnOperation",
        "OwnedOperationsReserveOnceAndRetainSchedulesUntilCancellation",
        "ScheduledChildrenFenceStaleLeasesAndProtectTheirParent",
        "RejectedCancellationLeavesDueWorkClaimableBeforeTheCallerCommits",
        "RepeatedInitializationPreservesPendingBatchesAndSchedules",
    ),
    "Outbox.EntityFrameworkCore.Tests.EntityFrameworkProducerTests": (
        "RetryingTheWholeTransactionCommitsOneOrderAndOneBatch",
    ),
    "Recovery.Tests.RecoveryStoreTests": (
        "EndpointPagingUsesTheScopedStoreIndex",
        "HandoffSurvivesRestartAndOnlyTheCurrentLeaseCanFinish",
    ),
    "Operations.Tests.Management.IncidentTests": ("AuthorizedResumeSurvivesRestartAndPreservesEndpointIsolation",),
}
SQL_ONLY = {
    "Inbox.Tests.SqlServerReceiptTests": (
        "ConcurrentOutboxInitializersCreateOnlyMissingIndexes",
        "QuotedTableAndSuppressedCountsPreserveReceiptSemantics",
    ),
    "Sagas.Tests.SqlServerSagaIdentityTests": (
        "AChangedIndexCannotTurnAConflictIntoAnApparentlySuccessfulInsert",
        "ExactKeysSeparateNamesAndKeysAfterRepeatedCreation",
        "PendingMessagesKeepExactKeysAcrossStoreRestart",
        "ReadPageAsync_SkipsIncompleteUtf16Identities",
    ),
    "Sagas.Tests.SqlServerSagaWriteTests": (
        "NoCountCannotHideAnOptimisticConflict",
        "ProvisioningAQuotedIdentifierTwiceLeavesOneWorkingIndex",
    ),
    "Sagas.Tests.SqlServerSagaStoreSchemaTests": (
        "EnsureCreatedAsync_WhenEverythingExists_LeavesItAndItsDataAlone",
        "EnsureCreatedAsync_WhereNothingExistsYet_CreatesEverythingTheStoreNeeds",
    ),
    "Sagas.Tests.SqlServerSagaStateStoreTests": (
        "Deadline_QuarantineAndResumeFenceCompetingWorkers",
        "DeleteAsync_WhenTheSagaWasAlreadyDeleted_ThrowsAConflict",
        "DeleteAsync_WhenTheSagaWasReplacedUnderTheSameKey_ThrowsAConflictAndKeepsTheReplacement",
        "DeleteAsync_WithAStaleVersion_ThrowsAConflictAndKeepsTheSaga",
        "DeleteAsync_WithTheVersionThatWasLoaded_RemovesTheSaga",
        "ExactIdentityDistinguishesSimilarNamesAndKeys",
        "FindAsync_ForAnotherSagaNameWithTheSameKey_FindsNothing",
        "FindAsync_WhenNothingIsStored_ReturnsNull",
        "FindMaintenanceKeysAsync_ProtectsOrderAndExpiryAcrossWrites",
        "FindPendingKeysAsync_IgnoresTheMessageBodyAndLaterDeliveries",
        "FindPendingKeysAsync_KeepsEquivalentJsonEncodings",
        "FindPendingKeysAsync_RequiresTheExactSagaNameAndReceipt",
        "FindPendingKeysAsync_WithACancelledToken_CancelsTheLookup",
        "FindWithUnsentMessagesAsync_FiltersByRegisteredNameBeforeTakingThePage",
        "FindWithUnsentMessagesAsync_FindsRegisteredNamesBeyondProviderParameterLimits",
        "FindWithUnsentMessagesAsync_FindsSagasWithUnsentMessagesChangedBeforeTheCutOff",
        "FindWithUnsentMessagesAsync_LeavesOutSagasChangedSinceTheCutOff",
        "FindWithUnsentMessagesAsync_LimitsTheNumberOfMatchingSagas",
        "FindWithUnsentMessagesAsync_WithNoRegisteredNames_ReturnsNothing",
        "InsertAsync_ForAFinishedSagaWithUnsentMessages_StoresThemWithoutState",
        "InsertAsync_ReturnsTheVersionFindAsyncThenReports",
        "InsertAsync_ThenFindAsync_ReturnsTheStateWithAVersion",
        "InsertAsync_WhenTheSagaAlreadyExists_ThrowsAConflictAndKeepsTheFirstState",
        "InsertAsync_WithTheLongestNameAndKeyEveryStoreHolds_StoresThemWhole",
        "InvalidVersionsNeverBypassConcurrency",
        "ReadPageAsync_PreservesExclusiveProgressAndScope",
        "Replay_PreservesIdentityWhenThePublishingClassIsRenamed",
        "UpdateAsync_ReturnsTheNewVersion_WhichTheNextUpdateCanUse",
        "UpdateAsync_WhenBothTheOriginalAndReplacementWereUpdatedOnce_RejectsTheOriginalVersion",
        "UpdateAsync_WhenTheSagaWasDeleted_ThrowsAConflict",
        "UpdateAsync_WhenTheSagaWasReplacedUnderTheSameKey_ThrowsAConflictAndKeepsTheReplacement",
        "UpdateAsync_WithAStaleVersion_ThrowsAConflictAndKeepsTheNewerState",
        "UpdateAsync_WithStateUnsentMessagesAndHandledMessageIds_ReadsAllThreeBack",
        "UpdateAsync_WithTheVersionThatWasLoaded_StoresTheNewStateWithANewVersion",
    ),
}
FILTER = "Category=Integration&(FullyQualifiedName~.SqlServer|" + "|".join(
    "FullyQualifiedName~." + suite.split(".")[-1] + "." for suite in SHARED) + ")"


def flags(*names):
    return tuple(", ".join(f"{k}: {v}" for k, v in zip(names, values))
                 for values in product((False, True), repeat=len(names)))


VARIANTS = {
    "AConcurrentDeliveryIsADuplicateOnlyIfTheFirstTransactionCommits": flags("commit"),
    "ConcurrentDeliveryIsADuplicateOnlyIfTheFirstTransactionCommits": flags("commit"),
    "ConcurrentOutboxInitializersCreateOnlyMissingIndexes": flags("dropPending", "dropCompleted", "dropParked"),
    "QuotedTableAndSuppressedCountsPreserveReceiptSemantics": flags("useOutbox"),
    "ExactIdentityDistinguishesSimilarNamesAndKeys": tuple(
        f'first: "{a}", second: "{b}"' for a, b in (("A", "a"), ("a", "a "), ("\u00e9", "e\u0301"), ("/#?%", "%2F#?%"))
    ),
    "InvalidVersionsNeverBypassConcurrency": tuple(
        f'delete: {delete}, version: "{version}"' for delete, version in product((False, True), ("*", ""))
    ),
}


# The generic store contracts are also implemented by the in-memory stores.
# A class name alone cannot establish which fixture ran those contracts.
FIXTURES = {
    "Sagas.Tests.SqlServerSagaStateStoreTests": "SqlServerSagaStateStoreFixture",
    "Sagas.Tests.SqlServerSagaStoreSchemaTests": "SqlServerSagaStoreSchemaFixture",
    "Sagas.Tests.SqlServerSagaIdentityTests": "IdentityFixture",
    "Sagas.Tests.SqlServerSagaWriteTests": "WriteFixture",
}


def expected_cases(*, full=False):
    for suite, methods in (SHARED | SQL_ONLY).items():
        fixture = f"fixture: {FIXTURES[suite]} {{ }}" if suite in FIXTURES else ""
        engines = ["SQLSERVER", "POSTGRESQL"] if suite in SHARED else [None]
        if suite.startswith(("Recovery.", "Operations.")):
            engines.append("MONGODB")
        for method, engine in product(methods, engines):
            variable = f'variable: "ROUTE66_{engine}_CONNECTION_STRING"' if engine else ""
            for variant in VARIANTS.get(method, ("",)):
                arguments = ", ".join(filter(None, (variable, variant, fixture)))
                yield (f"Late4dTrain.Route66.{suite}.{method}", arguments), (
                    "NotExecuted" if not full and engine in ("POSTGRESQL", "MONGODB") else "Passed")


def case_key(method, display):
    require(display.startswith(method + "(") and display.endswith(")"), "Unexpected test display name")
    # Remove only AutoFixture's generated trailing Guid, preserving fixture identity.
    arguments = display[len(method) + 1:-1]
    arguments = re.sub(r"(?:^|, )(?:id|orderId): [0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$",
                       "", arguments)
    return method, arguments


def verify(directory: Path, since: str, *, full=False) -> int:
    """Count passing inventory rows. The full run also requires the shared providers."""
    try:
        return _verify(directory, utc(since), full)
    except (ValueError, LookupError, OSError, OverflowError, ET.ParseError):
        raise ValueError("Incomplete or invalid SQL container results") from None


def _verify(directory, since, full):
    remaining = dict(expected_cases(full=full))
    tracked = {method for method, _ in remaining}
    seen, executions, runs = set(), set(), set()
    now = datetime.now(timezone.utc)
    passed = 0
    max_files = len(assemblies())
    for path in directory.glob("*.trx"):
        info = path.lstat()
        require(len(runs) < max_files and stat.S_ISREG(info.st_mode) and info.st_nlink == 1
                and 0 < info.st_size <= 8 * 1024 * 1024, "Invalid TRX file")
        data = path.read_bytes()
        require(b"\x00" not in data and b"<!DOCTYPE" not in data, "Invalid TRX XML")
        root = ET.fromstring(data.decode("utf-8-sig"))
        run = root.get("id")
        require(run and run not in runs, "Duplicate TRX run")
        runs.add(run)
        times, = root.findall("{*}Times")
        summary, = root.findall("{*}ResultSummary")
        require(summary.get("outcome") == "Completed", "Incomplete run")
        start, end = utc(times.get("start", "")), utc(times.get("finish", ""))
        require(since <= start <= end <= now, "Stale TRX file")

        definitions, names = {}, set()
        for unit in root.findall(".//{*}UnitTest"):
            test_id = unit.get("id")
            methods = unit.findall("{*}TestMethod")
            require(test_id and test_id not in definitions and len(methods) == 1, "Invalid test definition")
            method = methods[0]
            assembly = unit.get("storage", "").replace("\\", "/").split("/")[-1].lower()
            suite = method.attrib["className"]
            require(assembly.endswith(".tests.dll") and suite.lower().startswith(assembly[:-4] + "."),
                    "Wrong test assembly")
            names.add(assembly)
            definitions[test_id] = suite + "." + method.attrib["name"]
        rows = root.findall(".//{*}UnitTestResult")
        require({row.get("testId") for row in rows} == definitions.keys(), "Missing test or definition")
        # VSTest emits a completed file with zero counters for unselected projects.
        if rows:
            require(len(names) == 1 and names.isdisjoint(seen), "Mixed or repeated assembly")
            seen.update(names)
        successes = 0
        for row in rows:
            key = row.get("executionId")
            require(key and key not in executions, "Missing or duplicate execution")
            executions.add(key)
            require(start <= utc(row.attrib["startTime"]) <= utc(row.attrib["endTime"]) <= end, "Stale execution")
            method = definitions[row.attrib["testId"]]
            outcome = row.attrib["outcome"]
            if full and method not in tracked:
                # The full-suite verifier checks the unrelated methods separately.
                require(outcome == "Passed", "Unexpected non-SQL outcome")
            else:
                case = case_key(method, row.attrib["testName"])
                require(remaining.pop(case, None) == outcome, "Unexpected case, provider or outcome")
                passed += outcome == "Passed"
            successes += outcome == "Passed"
        counters, = summary.findall("{*}Counters")
        # The VSTest TRX logger includes skipped rows in total, but can report
        # zero notExecuted. The exact skip inventory is checked above.
        require(int(counters.attrib["total"]) == len(rows)
                and int(counters.attrib["passed"]) == int(counters.attrib["executed"]) == successes
                and int(counters.attrib["notExecuted"]) in (0, len(rows) - successes)
                and all(int(counters.attrib[key]) == 0 for key in ("failed", "aborted", "error", "timeout")),
                "Invalid TRX counters")
    require(not remaining, "Missing SQL test cases")
    return passed
