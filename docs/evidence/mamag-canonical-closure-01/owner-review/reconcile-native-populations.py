"""Compare only exact operator, source span, original text and replacement identities."""

from collections import Counter
from difflib import SequenceMatcher
import json
from pathlib import Path
import sys

CAMPAIGNS = {
    'runtime-retry': 'RetryPolicy.cs',
    'language-directory-store': 'DirectoryWorkflowDefinitionStore.cs',
}
EXECUTABLE = {'Killed', 'Survived', 'NoCoverage', 'Timeout'}


def load(root, campaign):
    cell = root / campaign
    native = json.loads((cell / 'mutation-report.json').read_bytes())
    file, = (record for name, record in native['files'].items() if name.endswith(CAMPAIGNS[campaign]))
    source = file['source'].splitlines(keepends=True)
    mutants = {}
    for mutant in file['mutants']:
        start, end = (mutant['location'][bound] for bound in ('start', 'end'))
        span = tuple(position[part] for position in (start, end) for part in ('line', 'column'))
        if start['line'] == end['line']:
            original = source[span[0] - 1][span[1] - 1 : span[3] - 1]
        else:
            original = source[span[0] - 1][span[1] - 1 :] + ''.join(source[span[0] : span[2] - 1]) + source[span[2] - 1][:span[3] - 1]
        key = (span, mutant['mutatorName'], original, mutant['replacement'])
        if key in mutants:
            raise ValueError(f'Ambiguous exact mutant identity in {campaign}: {key}')
        mutants[key] = {'id': mutant['id'], 'status': mutant['status'], 'coveredBy': mutant.get('coveredBy', []),
                        'killedBy': mutant.get('killedBy', []), 'statusReason': mutant.get('statusReason')}
    admitted = json.loads((cell / 'normalization.json').read_bytes())['data']
    return mutants, admitted, source


def align_old_spans(mutants, old_source, new_source):
    aligned = {}
    removed = {}
    block_mapping = {}
    for start_old, start_new, count in SequenceMatcher(None, old_source, new_source, autojunk=False).get_matching_blocks():
        for offset in range(count):
            block_mapping[start_old + offset + 1] = (start_new - start_old, start_old + 1)
    for key, record in mutants.items():
        span, operator, original, replacement = key
        lo, hi = block_mapping.get(span[0]), block_mapping.get(span[2])
        if lo is None or lo != hi:
            removed[key] = record
            continue
        offset, _ = lo
        aligned[((span[0] + offset, span[1], span[2] + offset, span[3]), operator, original, replacement)] = record
    return aligned, removed


def classify(campaign, key, successor):
    span, operator, original, replacement = key
    line = span[0]
    if campaign == 'runtime-retry':
        if original == 'delay > MaximumDelay' and replacement == 'delay >= MaximumDelay':
            return 'equivalent at equality: the cap assigns the identical TimeSpan value'
        if 'jitter' in (original + replacement).lower() or line >= 65:
            return 'jitter boundary or missing deterministic witness'
        if line <= 42:
            return 'exception-classification boundary'
        if line <= 54:
            return 'validation boundary'
        return 'delay arithmetic, cap or saturation boundary'
    if line >= 110 and successor['status'] == 'NoCoverage':
        return 'Unix-only publication contract outside Windows native coverage'
    if line <= 34:
        return 'construction or input-validation boundary'
    if line <= 64:
        return 'content verification, lookup or key-projection boundary'
    if 'checked' in original or 'checked' in operator:
        return 'potentially redundant under the size guard; equivalence unproven'
    if original == 'FileShare.Read | FileShare.Delete':
        return 'successor sharing-contract mutation; original witness uses a Windows DELETE handle in the ordinary suite'
    if 'true' == replacement and line in (73, 84):
        return 'I/O mode and cancellation boundary; timing equivalence unproven'
    return 'read, write, retirement or conflict behavior witness'


def row(key, left, right, campaign):
    span, operator, original, replacement = key
    entry = {'span': span, 'operator': operator, 'original': original, 'replacement': replacement,
             'baseline': left, 'successor': right}
    if right and right['status'] in {'NoCoverage', 'Survived', 'Timeout'}:
        entry['classification'] = classify(campaign, key, right)
    return entry


def main():
    baseline, successor, destination = (Path(arg) for arg in sys.argv[1:])
    report = {}
    for campaign in CAMPAIGNS:
        old, old_metrics, old_source = load(baseline, campaign)
        new, new_metrics, new_source = load(successor, campaign)
        old, removed = align_old_spans(old, old_source, new_source)
        common = old.keys() & new.keys()
        comparable = [key for key in common if old[key]['status'] in EXECUTABLE and new[key]['status'] in EXECUTABLE]
        report[campaign] = {
            'baseline_canonical': old_metrics, 'successor_canonical': new_metrics,
            'matched_executable_transitions': {f'{a} -> {b}': n for (a, b), n in sorted(Counter(
                (old[key]['status'], new[key]['status']) for key in comparable).items())},
            'changed_status': [row(key, old[key], new[key], campaign) for key in sorted(common)
                               if old[key]['status'] != new[key]['status']],
            'removed_or_rewritten': [row(key, old[key], None, campaign) for key in sorted(old.keys() - new.keys())]
                                      + [row(key, removed[key], None, campaign) for key in sorted(removed)],
            'new_or_shifted': [row(key, None, new[key], campaign) for key in sorted(new.keys() - old.keys())],
            'all_successor_undetected': [row(key, old.get(key), new[key], campaign) for key in sorted(new)
                                        if new[key]['status'] in {'Survived', 'NoCoverage', 'Timeout'}],
            'identity_method': 'Exact operator, original bytes and replacement on unchanged source lines, with line offsets aligned.',
        }
        print(campaign, report[campaign]['matched_executable_transitions'])
    destination.write_text(json.dumps(report, indent=2) + '\n', encoding='utf-8')


if __name__ == '__main__':
    main()
