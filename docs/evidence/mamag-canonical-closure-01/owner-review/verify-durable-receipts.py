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
        advanced_receipt = "historicalRetryPolicySha256" in receipt
        checkpoints = dict(expected)
        policy = None
        if advanced_receipt:
            checkpoints["rollback-before-restore"] = (2, 2)
            assert receipt["restoredDatabaseSha256"] == receipt["baselineDatabaseSha256"]
            assert receipt["databaseBeforeRestoreSha256"] != receipt["baselineDatabaseSha256"]
            policy = (cell / "baseline/retry-policy.json").read_bytes()
            assert sha256(policy).hexdigest() == receipt["historicalRetryPolicySha256"].lower()
            policy_data = json.loads(policy)
            assert policy_data["MaxAttempts"] == 3 and policy_data["NonRetryableErrorTypes"] == ["Penghou.Zhinu.WorkflowStateException"]
            for name in ("02-resume.log", "04-before-restore.log"):
                process = json.loads((cell / name).read_bytes())
                assert process["RecoveredAfterCancellation"] is True and process["ConcurrentDefinitionWrites"] == 8
        for label, (native_status, compiled_status) in checkpoints.items():
            path = cell / label
            database = path / "workflows.db"
            if label == "baseline":
                assert sha256(database.read_bytes()).hexdigest() == receipt["baselineDatabaseSha256"].lower()
            if label == "rollback-before-restore":
                assert sha256(database.read_bytes()).hexdigest() == receipt["databaseBeforeRestoreSha256"].lower()
            if advanced_receipt:
                assert (path / "retry-policy.json").read_bytes() == policy
            if advanced_receipt and label in ("successor", "rollback-before-restore"):
                (published,) = (path / "definitions").glob("plan-*.json")
                assert published.read_bytes() == original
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
        results[f"{platform}/{framework}"] = {"schema_version": schema_versions.pop(), "compiled_fingerprint": seed["CompiledFingerprint"],
                                                "historical_retry_and_explicit_restore": advanced_receipt, "branches": branches}
output.write_text(json.dumps(results, indent=2) + "\n", encoding="utf-8")
print(f"Read-only inspection confirmed SQLite state, effects and exact plan pins for {len(results)} cells.")
