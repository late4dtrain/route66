"""Write aggregate TRX outcomes without including test names, arguments, paths or output."""

import sys
from collections import Counter
from pathlib import Path
from xml.etree import ElementTree


def summary(directory: Path) -> str:
    counts = Counter()
    for path in directory.glob("*.trx"):
        for row in ElementTree.parse(path).iterfind(".//{*}UnitTestResult"):
            counts[row.get("outcome")] += 1
    if not counts:
        raise ValueError("No test results found")

    # Only fixed labels and numeric counts may reach the public job summary.
    other = counts.total() - counts["Passed"] - counts["Failed"] - counts["NotExecuted"]
    return ("| Total | Passed | Failed | Skipped | Other |\n"
            "| ---: | ---: | ---: | ---: | ---: |\n"
            f'| {counts.total()} | {counts["Passed"]} | {counts["Failed"]} | {counts["NotExecuted"]} | {other} |')


if __name__ == "__main__":
    try:
        print(summary(Path(sys.argv[1])))
    except (OSError, ElementTree.ParseError, ValueError):
        sys.exit("Unable to summarise test results. Check the local TRX output.")
