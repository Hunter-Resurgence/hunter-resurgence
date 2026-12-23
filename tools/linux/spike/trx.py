#!/usr/bin/env python3
"""Reads a TRX report of the tests run under Proton (issue #2216).

trx.py <trx> <md> <log>   writes the totals and one row per failed test; without a report, the end of the run's console log
"""
import sys
import xml.etree.ElementTree as ET


def results(path):
    """(class, test, outcome, error message) of every result."""
    root = ET.parse(path).getroot()
    classes = {t.get("id"): m.get("className", "") for t in root.findall(".//{*}UnitTest") if (m := t.find("{*}TestMethod")) is not None}
    for r in root.findall(".//{*}UnitTestResult"):
        cls = classes.get(r.get("testId"), "")
        yield cls.rsplit(".", 1)[-1], r.get("testName", "").removeprefix(cls + "."), r.get("outcome"), r.findtext(".//{*}ErrorInfo/{*}Message") or ""


def cell(text):
    return text.replace("|", "\\|")


def report(trx, md, log):
    try:
        all_results = list(results(trx))
    except (OSError, ET.ParseError) as e:
        with open(log, encoding="utf-8", errors="replace") as f:
            tail = f.read().splitlines()[-60:]
        lines = [f"Totals: no report, the run was stopped or did not start ({type(e).__name__})", "", "```", *tail, "```"]
    else:
        failed = [r for r in all_results if r[2] not in ("Passed", "NotExecuted")]
        skipped = sum(r[2] == "NotExecuted" for r in all_results)
        lines = [f"Totals: {len(all_results)} tests, {len(all_results) - len(failed) - skipped} passed, {len(failed)} failed, {skipped} not run",
                 "", "| Class | Test | Error |", "|---|---|---|"]
        for cls, test, _, message in sorted(failed):
            first = next((line for line in message.splitlines() if line.strip()), "")
            lines.append(f"| {cell(cls)} | {cell(test)} | {cell(first[:300])} |")
    with open(md, "w", encoding="utf-8") as f:
        f.write("\n".join(lines) + "\n")
    print(lines[0])


if __name__ == "__main__":
    report(*sys.argv[1:])
