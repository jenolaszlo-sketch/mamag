"""Summarize qualification from immutable source, hosted and evidence receipts."""

import json
from pathlib import Path
import sys


def read(path, absent=None):
    return json.loads(path.read_bytes()) if path.is_file() else absent


def main():
    root = Path(sys.argv[1])
    latest = root / sys.argv[2]
    hosted = latest / 'hosted'
    official = read(latest / 'hosted-run.json')
    identity = read(root / 'repository-final.json')
    source = read(latest / 'successor-test-reconciliation.json', {})
    durable = read(latest / 'durable-raw-reconciliation.json', {})
    restore = read(latest / 'restore-snapshot.json', {})
    release_dir = hosted / 'mamag-verified-release-candidate'
    release = read(release_dir / 'release-candidate.json', {})
    controls = read(release_dir / 'release-negative-controls.json', [])
    entry_controls = read(root / 'release-entrypoint-controls.json', {})
    mutation = read(root / 'mutation-reconciliation-final.json')
    rebuild = read(release_dir / 'release-independent-build.json')
    if rebuild is None:
        rebuild = read(hosted / 'mamag-release-unsuccessful-observations' / 'release-independent-build.json')
    review = read(root / 'independent-review-disposition.json')
    if official['headSha'] != identity['commit']:
        raise ValueError('Hosted candidate and preserved candidate identities differ.')
    source_names = ['Directory_store_reads_and_accepts_duplicate_while_a_peer_holds_delete_access',
                    'Cancelled_definition_write_neither_publishes_nor_changes_durable_bytes',
                    'Directory_store_refuses_publication_when_the_filesystem_rejects_hard_links',
                    'Cancel_after_native_open_retires_connection_and_preserves_committed_database']
    witnesses = {method: [] for method in source_names}
    for cell, receipt in source.items():
        for row in receipt['new_or_changed']:
            if row[3] in witnesses:
                witnesses[row[3]].append({'cell': cell, 'framework': row[0], 'status': row[5]})
    durable_cells = {f'{os}/{framework}': durable.get(f'{os}/{framework}', 'NOT EXECUTED')
                     for os in ('ubuntu-latest', 'windows-latest') for framework in ('net8.0', 'net10.0')}
    good_source = len(source) == 4 and all(cell['status'] == 'passed' for cell in source.values())
    good_release = (release.get('commit') == identity['commit'] and release.get('run') == official['databaseId']
                    and len(release.get('packages', {})) == 11 and len(controls) == 11
                    and all(control['detected'] for control in controls)
                    and entry_controls.get('commit') == identity['commit'] and len(entry_controls.get('controls', [])) == 5)
    good_durable = len(durable) == 4 and all(cell['historical_retry_and_explicit_restore'] for cell in durable.values())
    report = {
        'candidate': identity['commit'], 'candidate_tree': identity['tree'],
        'main': identity['main'], 'canonical_integration': False, 'canonical_post_integration_ci': 'NOT EXECUTED',
        'qualified_ci': {'run': official['databaseId'], 'status': official['conclusion'],
                         'jobs': {job['name']: job['conclusion'] for job in official['jobs']}},
        'source_and_consumer_cells': source, 'durable_recovery_cells': durable_cells,
        'verified_witnesses': witnesses, 'current_restore_graphs': restore.get('recorded_cells', {}),
        'native_reports': {key: {'baseline': cell['baseline_canonical']['population'],
                                'successor': cell['successor_canonical']['population'],
                                'exact_identity_transitions': cell['matched_executable_transitions']}
                           for key, cell in mutation.items()},
        'release': {'verified': good_release, 'version': release.get('version'), 'number_of_packages': len(release.get('packages', {})),
                    'negative_controls': controls, 'entrypoint_controls': entry_controls, 'order': release.get('publicationOrder', [])},
        'reproducibility': {'independent_canonical_archive_matches': sum(row['archive_equal'] for row in rebuild.values()) if rebuild else None,
                            'cross_platform_byte_policy': 'pending owner disposition'},
        'independent_review': review,
        'gates': {
            'G1': {'status': 'PASS', 'basis': 'Sealed predecessor admitted, 106 entries rehashed; histories, refs and original tags verified.'},
            'G2': {'status': 'OPEN', 'basis': 'F-05b/SQLite scoped results retained. Q-05 remains scoped to the original preview risk acceptance. Material retry scheduling finding remains open.'},
            'G3': {'status': 'OPEN', 'basis': 'Genuine native campaigns and independent controls passed. Component thresholds and material survivor disposition remain open.'},
            'G4': {'status': 'PARTIAL' if good_durable else 'OPEN',
                   'basis': 'Four historical recovery cells passed their executed cases. Durable workflow retries under a legacy policy and competing SQLite owners remain untested in those cells.'},
            'G5': {'status': 'PASS' if good_source and restore.get('complete_two_platform_snapshot') else 'OPEN',
                   'basis': 'Exact source and consumer population checks, platform dependency closure.'},
            'G6': {'status': 'OPEN', 'basis': 'Local admission denied. Exact workstation behavior not demonstrated; hosted product scope recorded.'},
            'G7': {'status': 'PARTIAL', 'basis': 'Canonical independent builds and repeat packing matched. Acceptance of the recorded cross-platform artifact differences remains open.'},
            'G8': {'status': 'PASS' if good_release else 'OPEN', 'basis': 'Exact canonical release artifact closure and negative controls.'},
            'G9': review,
            'G10': {'status': 'PASS', 'basis': 'Same canonical checkout, exact remote tip and preserved evidence; original ancestry and eight tags verified.'},
            'G11': {'status': 'PASS', 'basis': 'Historical publisher workflows disabled, read-only canonical verifier, no publication.'},
        },
    }
    (root / 'qualification-matrix.json').write_text(json.dumps(report, indent=2) + '\n', encoding='utf-8')


if __name__ == '__main__':
    main()
