from hashlib import sha256
import json
from pathlib import Path
import sqlite3
import sys

root, output = (Path(arg) for arg in sys.argv[1:])
expected = {"baseline": (1, 0), "successor": (2, 2), "incompatible": (1, 3), "rollback": (2, 2)}
results = {}
for platform in ("ubuntu-latest", "windows-latest"):
    for framework in ("net8.0", "net10.0"):
        cell = root / f"mamag-durable-migration-{platform}" / framework
        receipt = json.loads((cell / "result.json").read_bytes())
        seed = json.loads((cell / "baseline/predecessor.json").read_bytes())
        original = (cell / "baseline/plan.json").read_bytes()
        schema_versions = set()
        branches = {}
        assert receipt["status"] == "passed" and receipt["baselineRun"] == 49153228541
        assert sha256(original).hexdigest() == receipt["preservedPlanSha256"].lower()
        for label, (native_status, compiled_status) in expected.items():
            path = cell / label
            database = path / "workflows.db"
            if label == "baseline":
                assert sha256(database.read_bytes()).hexdigest() == receipt["baselineDatabaseSha256"].lower()
            assert (path / "plan.json").read_bytes() == original
            assert (path / "provider-effects.txt").read_text(encoding="utf-8-sig").splitlines() == ["once"]
            with sqlite3.connect(database.as_uri() + "?mode=ro&immutable=1", uri=True) as db:
                assert db.execute("PRAGMA quick_check").fetchall() == [("ok",)]
                schema_versions.update(row[0] for row in db.execute("SELECT version FROM zhinu_schema"))
                run = dict(db.execute("SELECT workflow_name, status FROM workflow_runs"))
                assert run == {"migration-native": native_status, "migration-compiled": compiled_status}
                assert db.execute("SELECT input_type FROM workflow_runs WHERE workflow_name='migration-native'").fetchone()[0] == seed["NativeInputType"]
                pin, error = db.execute("SELECT definition_fingerprint, error_json FROM workflow_runs WHERE workflow_name='migration-compiled'").fetchone()
                assert pin == seed["CompiledFingerprint"]
                (step_id, step_status), = db.execute("SELECT id, status FROM workflow_steps WHERE step_key='provider'")
                assert step_id.lower() == seed["CommittedStep"].lower() and step_status == 2
                if label == "incompatible":
                    assert "fingerprint does not match" in error
                    assert db.execute("SELECT COUNT(*) FROM workflow_steps WHERE workflow_run_id=? COLLATE NOCASE", (seed["CompiledRun"],)).fetchone()[0] == 0
            branches[label] = {"native_status": native_status, "compiled_status": compiled_status, "effects": 1}
        assert len(schema_versions) == 1
        results[f"{platform}/{framework}"] = {"schema_version": schema_versions.pop(), "compiled_fingerprint": seed["CompiledFingerprint"], "branches": branches}
output.write_text(json.dumps(results, indent=2) + "\n", encoding="utf-8")
print(f"Read-only inspection confirmed SQLite state, effects and exact plan pins for {len(results)} cells.")
