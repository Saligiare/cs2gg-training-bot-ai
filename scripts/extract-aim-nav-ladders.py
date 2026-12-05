#!/usr/bin/env python3
"""Extract directed ladder links from the pinned CS2 NAV v36 source files."""

import argparse
import gzip
import hashlib
import json
import struct
from pathlib import Path


DATA = Path(__file__).resolve().parents[1] / 'data'


class NavReader:
    def __init__(self, data):
        self.data = data
        self.offset = 0

    def read(self, fmt):
        fmt = '<' + fmt
        values = struct.unpack_from(fmt, self.data, self.offset)
        self.offset += struct.calcsize(fmt)
        return values

    def u32(self):
        return self.read('I')[0]

    def skip(self, length):
        self.offset += length
        if self.offset > len(self.data):
            raise ValueError('truncated NAV file')

    def skip_kv3(self):
        self.offset = (self.offset + 7) & ~7
        magic = self.u32()
        version = magic & 255
        if magic >> 8 != 0x4b5633 or not 2 <= version <= 5:
            raise ValueError('unsupported NAV KV3 header')
        self.skip(16)
        compression = self.u32()
        self.skip(24)
        raw, packed, blobs, blob_size = self.read('4I')
        if compression > 2 or blobs or blob_size:
            raise ValueError('unsupported NAV KV3 framing')
        if version >= 4:
            self.skip(8)
        if version == 5:
            raw_first, packed_first, raw_second, packed_second = self.read('4I')
            raw, packed = raw_first + raw_second, packed_first + packed_second
            self.skip(32)
        self.skip(packed if compression else raw)


def ladder_links(data, embedded_areas):
    # Source2 Viewer NavMeshFile, NavMeshArea and NavMeshLadder describe the
    # v36 sections. Walk the same sections to read references and endpoints.
    nav = NavReader(data)
    if nav.read('2I') != (0xfeedface, 36):
        raise ValueError('expected the pinned NAV v36 format')
    nav.skip(5)
    for _ in range(nav.read('H')[0]):
        nav.skip(nav.read('H')[0])
    nav.skip(1)
    nav.skip_kv3()

    nav.skip(nav.u32() * 12)
    polygons = []
    for _ in range(nav.u32()):
        corners = nav.read('B')[0]
        nav.skip(corners * 4)
        polygons.append((corners, nav.u32() != 0xffffffff))
    if nav.u32() & 1:
        nav.skip(nav.u32() * 12)
    for _ in range(nav.u32()):
        nav.offset = data.index(0, nav.offset) + 1
        nav.skip(48)
    nav.skip_kv3()

    above, below = {}, {}
    for _ in range(nav.u32()):
        area = nav.u32()
        nav.skip(8)
        hull, polygon = nav.read('BI')
        corners, movable = polygons[polygon]
        nav.skip(4)
        for _ in range(corners):
            nav.skip(nav.u32() * 8)
        nav.skip(nav.read('B')[0] * 17)
        if nav.u32() != 0:
            raise ValueError('unsupported legacy NAV encounter data')
        area_above = nav.read(f'{nav.u32()}I')
        area_below = nav.read(f'{nav.u32()}I')
        if area not in embedded_areas:
            continue
        if hull != 0 or movable:
            raise ValueError(f'embedded area {area} is not static player NAV')
        for ladder in area_above:
            above.setdefault(ladder, set()).add(area)
        for ladder in area_below:
            below.setdefault(ladder, set()).add(area)

    edges = set()
    ladder_ids = set()
    for _ in range(nav.u32()):
        ladder = nav.u32()
        ladder_ids.add(ladder)
        nav.skip(36)
        top_areas = embedded_areas.intersection(nav.read('4I'))
        bottom_areas = embedded_areas.intersection(nav.read('3I'))
        edges.update((area, target) for area in above.get(ladder, ()) for target in top_areas if area != target)
        edges.update((area, target) for area in below.get(ladder, ()) for target in bottom_areas if area != target)
    if (above.keys() | below.keys()) - ladder_ids:
        raise ValueError('area references a missing NAV ladder')
    return sorted(edges)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('nav_directory', type=Path, help='directory extracted from pinned navs.zip')
    parser.add_argument('--data-dir', type=Path, default=DATA, help='directory with the two input data archives')
    parser.add_argument('--output', type=Path, help='defaults to navigation-ladders.json.gz in the data directory')
    args = parser.parse_args()

    with gzip.open(args.data_dir / 'navigation-meshes.json.gz', 'rt') as source:
        meshes = json.load(source)
    with gzip.open(args.data_dir / 'cs2-parkour-coordinates.json.gz', 'rt') as source:
        coordinates = json.load(source)['maps']
    ladders = {}
    for name, rows in meshes.items():
        data = (args.nav_directory / f'{name}.nav').read_bytes()
        if hashlib.sha256(data).hexdigest() != coordinates[name]['navSha256']:
            raise ValueError(f'{name}: NAV file does not match the pinned source')
        ladders[name] = ladder_links(data, {area[0] for area in rows})
        print(f'{name}: {len(ladders[name])} directed ladder links')

    content = (json.dumps(ladders, sort_keys=True, separators=(',', ':')) + '\n').encode()
    destination = args.output or args.data_dir / 'navigation-ladders.json.gz'
    with destination.open('wb') as file:
        with gzip.GzipFile(filename='', fileobj=file, mode='wb', mtime=0) as output:
            output.write(content)


if __name__ == '__main__':
    main()
