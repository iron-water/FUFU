#!/usr/bin/env python3
"""Generate or check Chrix's installed, fully inlined permission declarations."""
import argparse
import json
from pathlib import Path


def render(root):
    provider = (root / 'api/provider-v1/contract.json').resolve()
    api = json.loads(provider.read_bytes())
    docs = {provider: api}

    def expand(value, file):
        if isinstance(value, list):
            return [expand(x, file) for x in value]
        if not isinstance(value, dict):
            return value
        siblings = {k: expand(v, file) for k, v in value.items() if k != '$ref'}
        if '$ref' not in value:
            return siblings
        path, _, pointer = value['$ref'].partition('#')
        src = (file.parent / path).resolve() if path else file
        if src not in docs:
            docs[src] = json.loads(src.read_bytes())
        node = docs[src]
        for segment in pointer.split('/')[1:]:
            node = node[segment.replace('~1', '/').replace('~0', '~')]
        return expand(node, src) | siblings

    titles = {
        'machine.arch': 'Guest architecture', 'machine.image': 'Guest image',
        'machine.cpus': 'Guest CPUs', 'machine.ramMiB': 'Guest RAM (MiB)', 'machine.live': 'Live machine',
        'network.egress': 'Egress policy', 'hostCommands': 'Host commands', 'shares': 'Host shares',
        'ports': 'Port publications', 'sharedMemory': 'Shared memory', 'computeBridge': 'Compute bridge',
        'events.enabled': 'Capture kernel events', 'events.writePrefixes': 'File-write capture prefixes',
        'events.retentionSeconds': 'Event retention (seconds)', 'budget.cpuTimeNs': 'CPU time budget (ns)',
        'budget.retiredInstructions': 'Retired instruction budget', 'budget.memoryBytes': 'Memory budget (bytes)',
        'budget.diskWriteBytes': 'Disk writes budget (bytes)', 'budget.networkRxBytes': 'Network RX budget (bytes)',
        'budget.networkTxBytes': 'Network TX budget (bytes)', 'budget.onExceed': 'On budget exhaustion',
    }
    keys = []
    for name, value in api['x-lockKeys'].items():
        item = {'key': name, 'title': titles[name.removeprefix('chrix.')],
                'schema': expand(value['schema'], provider), 'defaultValue': value['defaultValue'],
                'boundMode': value['boundMode'], 'feature': value['feature'], 'valueScopes': value['valueScopes'],
                'modelExposed': api['x-lockPolicy']['modelExposed'], 'promptVisible': api['x-lockPolicy']['promptVisible']}
        if 'notes' in value:
            item['description'] = value['notes']
        keys.append(item)
    assert len(keys) == len(titles) == 21
    return dict(sdk=2, id='chrix', name='Chrix', version='1.0.0', category='workspace',
                description='Chrix workspaces and session execution through the local Machine API.',
                enabledByDefault=False, fumo='FuFuCode.Extensions.Chrix.dll',
                faces={'app': 'FuFuCode.Extensions.Chrix.App.dll'}, permissionKeys=keys)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('chrix_root', type=Path)
    parser.add_argument('--write', action='store_true')
    args = parser.parse_args()
    path = Path(__file__).with_name('manifest.json')
    manifest = render(args.chrix_root)
    if args.write:
        path.write_bytes((json.dumps(manifest, ensure_ascii=False, indent=2) + '\n').encode('utf-8'))
    assert json.loads(path.read_bytes()) == manifest, 'manifest drift: regenerate from frozen provider-v1'
    print('PASS Chrix manifest: 21 inlined permission declarations match provider-v1')


if __name__ == '__main__':
    main()
