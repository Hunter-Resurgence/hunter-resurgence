#!/usr/bin/env python3
"""Reads a TRX report of the tests run under Proton (issue #2216).

trx.py passed <trx> <txt>   appends "passed" or "failed" and every test's outcome, error and output to <txt> and prints them; exit 0 when at least one ran and all passed
trx.py <trx> <md> <log>     writes the totals, the failures per class and one row per failed test; without a report, the end of the run's console log
"""
import collections
import sys
import xml.etree.ElementTree as ET


def results(path):
    """(class, test, outcome, error message, output) of every result."""
    root = ET.parse(path).getroot()
    classes = {t.get("id"): m.get("className", "") for t in root.findall(".//{*}UnitTest") if (m := t.find("{*}TestMethod")) is not None}
    for r in root.findall(".//{*}UnitTestResult"):
        cls = classes.get(r.get("testId"), "")
        yield (cls.rsplit(".", 1)[-1], r.get("testName", "").removeprefix(cls + "."), r.get("outcome"),
               r.findtext(".//{*}ErrorInfo/{*}Message") or "",
               "\n".join(m.text or "" for m in r.findall(".//{*}TextMessages/{*}Message")) or r.findtext(".//{*}StdOut") or "")


def passed(trx, txt):
    all_results = list(results(trx))
    ok = bool(all_results) and all(r[2] == "Passed" for r in all_results)
    text = ("passed\n" if ok else "failed\n") + "".join(f"{cls}.{test}: {outcome}\n{message}\n{output}\n" for cls, test, outcome, message, output in all_results)
    with open(txt, "a", encoding="utf-8") as f:
        f.write(text)
    print(text)
    return ok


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
                 "", "| Class | Failures |", "|---|---|",
                 *(f"| {cell(cls)} | {count} |" for cls, count in collections.Counter(r[0] for r in failed).most_common()),
                 "", "| Class | Test | Error |", "|---|---|---|"]
        for cls, test, _, message, _ in sorted(failed):
            first = next((line for line in message.splitlines() if line.strip()), "")
            lines.append(f"| {cell(cls)} | {cell(test)} | {cell(first[:300])} |")
    with open(md, "w", encoding="utf-8") as f:
        f.write("\n".join(lines) + "\n")
    print(lines[0])


if __name__ == "__main__":
    if sys.argv[1] == "passed":
        sys.exit(0 if passed(*sys.argv[2:]) else 1)
    report(*sys.argv[1:])
