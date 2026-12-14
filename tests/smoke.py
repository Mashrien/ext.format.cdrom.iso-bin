#!/usr/bin/env python3
"""Focused native-ABI smoke test. Uses isolated temporary files; no desktop or installed host changes."""
import ctypes
import gzip
import hashlib
import io
import json
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile

PLUGIN = Path(sys.argv[1] if len(sys.argv) > 1 else Path(__file__).resolve().parents[2] / 'MNX_Builds/ext.format.cdrom.iso-bin/linux-x64/ext.format.cdrom.iso-bin.mnxp')
lib = ctypes.CDLL(str(PLUGIN))
P = ctypes.c_void_p
I = ctypes.c_int
L = ctypes.c_int64
CANCEL = ctypes.CFUNCTYPE(I, P)
lib.mnx_plugin_abi_version.restype = ctypes.c_uint
lib.mnx_plugin_request.argtypes = [P, I, P, P, ctypes.POINTER(P), ctypes.POINTER(I)]
lib.mnx_plugin_read_entry.argtypes = [P, I, P, P, P, I, ctypes.POINTER(P), ctypes.POINTER(I)]
lib.mnx_plugin_open_entry_stream.argtypes = [P, I, P, P, ctypes.POINTER(P), ctypes.POINTER(P), ctypes.POINTER(I)]
lib.mnx_plugin_read_entry_at.argtypes = [P, L, P, I, P, P, ctypes.POINTER(I)]
lib.mnx_plugin_close_entry_stream.argtypes = [P]
lib.mnx_plugin_release.argtypes = [P]
checks = 0


def payload(operation, **kwargs):
    request = dict(operation=operation, hostVersion='3.0.1', minPluginVersion='1.0.0', maxPluginVersion='2.0.999')
    request.update(kwargs)
    return json.dumps(request).encode()


def decode(status, ptr, size):
    assert status == 0, f'Native status {status}'
    try:
        return json.loads(ctypes.string_at(ptr, size.value))
    finally:
        lib.mnx_plugin_release(ptr)


def invoke(operation, cancel=None, **kwargs):
    raw = payload(operation, **kwargs)
    response, size = P(), I()
    return decode(lib.mnx_plugin_request(raw, len(raw), cancel, None, ctypes.byref(response), ctypes.byref(size)), response, size)


def ok(operation, **kwargs):
    global checks
    result = invoke(operation, **kwargs)
    assert not result.get('error') and not result.get('cancelled'), result
    checks += 1
    return result


def bad(operation, **kwargs):
    global checks
    result = invoke(operation, **kwargs)
    assert result.get('error'), result
    checks += 1
    return result


def listing(archive):
    return {e['path']: e for e in ok('open', archivePath=str(archive))['entries']}


def preview(archive, name, content):
    global checks
    raw = payload('read', archivePath=str(archive), entryPath=name, entrySize=len(content))
    response, size = P(), I()
    wanted = min(len(content), 997)
    buffer = ctypes.create_string_buffer(wanted)
    result = decode(lib.mnx_plugin_read_entry(raw, len(raw), None, None, buffer, wanted, ctypes.byref(response), ctypes.byref(size)), response, size)
    assert not result.get('error'), result
    assert result['bytesRead'] == wanted and buffer.raw == content[:wanted]
    raw = payload('openEntryStream', archivePath=str(archive), entryPath=name, entrySize=len(content))
    stream = P()
    result = decode(lib.mnx_plugin_open_entry_stream(raw, len(raw), None, None, ctypes.byref(stream), ctypes.byref(response), ctypes.byref(size)), response, size)
    assert not result.get('error') and stream.value, result
    try:
        for offset in [0, max(0, len(content) - 123), 13, 0, len(content), len(content) + 100]:
            count = I()
            buffer = ctypes.create_string_buffer(197)
            status = lib.mnx_plugin_read_entry_at(stream, offset, buffer, 197, None, None, ctypes.byref(count))
            assert status == 0
            assert buffer.raw[:count.value] == content[offset:offset + 197]
        cancelled = CANCEL(lambda state: 1)
        count = I()
        assert lib.mnx_plugin_read_entry_at(stream, 0, buffer, 197, cancelled, None, ctypes.byref(count)) == 2
        assert count.value == 0
    finally:
        lib.mnx_plugin_close_entry_stream(stream)
    checks += 1


def native_stream_error(archive, name, wrong_size):
    global checks
    raw = payload('openEntryStream', archivePath=str(archive), entryPath=name, entrySize=wrong_size)
    response, size, stream = P(), I(), P()
    result = decode(lib.mnx_plugin_open_entry_stream(raw, len(raw), None, None, ctypes.byref(stream), ctypes.byref(response), ctypes.byref(size)), response, size)
    assert result.get('error') and not stream.value, result
    checks += 1


def run(*args):
    return subprocess.run(args, check=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE).stdout



def external_read(archive, name):
    with tempfile.TemporaryDirectory(prefix='mnx-iso-oracle-') as folder:
        output = Path(folder) / 'payload'
        run('xorriso', '-osirrox', 'on', '-indev', str(archive), '-extract', name, str(output))
        return output.read_bytes()


assert lib.mnx_plugin_abi_version() == 1
format_info = ok('describe')['format']
assert format_info['version'] == '1.0.0' and format_info['minHostVersion'] == '3.0.1'
assert format_info['versions'][0]['magicOffset'] == 32769
bad('negotiate', hostVersion='3.0.0')
with tempfile.TemporaryDirectory(prefix='mnx-optical-smoke-') as temporary:
    root = Path(temporary)
    source = root / 'files'
    source.mkdir()
    (source / 'empty').mkdir()
    content = bytes(range(251)) * 40
    member = source / 'hello λ.txt'
    member.write_bytes(content)
    extra = root / 'added.txt'
    extra.write_bytes(b'new member')
    replacement = root / 'replacement.txt'
    replacement.write_bytes(b'replaced data')
    iso = root / 'disc.iso'
    ok('create', archivePath=str(iso), sources=[str(source)])
    assert set(listing(iso)) == {'files', 'files/empty', 'files/hello λ.txt'}
    preview(iso, 'files/hello λ.txt', content)
    native_stream_error(iso, 'files/hello λ.txt', len(content)+1)
    assert external_read(iso, '/files/hello λ.txt') == content
    out = root / 'out.txt'
    ok('extract', archivePath=str(iso), outputs=[dict(entryPath='files/hello λ.txt', destination=str(out))])
    assert out.read_bytes() == content
    ok('add', archivePath=str(iso), sources=[str(extra)], folder='nested')
    ok('replace', archivePath=str(iso), entryPath='files/hello λ.txt', sources=[str(replacement)])
    ok('delete', archivePath=str(iso), entryPaths=['nested', 'files/empty'])
    preview(iso, 'files/hello λ.txt', b'replaced data')
    assert external_read(iso, '/files/hello λ.txt') == b'replaced data'
    original = iso.read_bytes()
    cancelled = CANCEL(lambda state: 1)
    assert invoke('add', cancel=cancelled, archivePath=str(iso), sources=[str(extra)])['cancelled']
    assert iso.read_bytes() == original
    protected = root / 'protected.iso'
    protected_data = bytearray(original)
    protected_data[0] = 1
    protected.write_bytes(protected_data)
    assert ok('open', archivePath=str(protected))['availableActions'] == 97
    bad('add', archivePath=str(protected), sources=[str(extra)])
    assert protected.read_bytes() == protected_data
    corrupt = root / 'corrupt.iso'
    corrupt.write_bytes(original[:33000])
    bad('open', archivePath=str(corrupt))
    link = root / 'link'
    link.symlink_to(member)
    bad('add', archivePath=str(iso), sources=[str(link)])
    for extension in ['.bin', '.cue']:
        image = root / ('raw' + extension)
        ok('create', archivePath=str(image), sources=[str(extra)])
        preview(image, 'added.txt', b'new member')
        ok('replace', archivePath=str(image), entryPath='added.txt', sources=[str(replacement)])
        preview(image, 'added.txt', b'replaced data')
    external_source = root / 'external-files'
    external_source.mkdir()
    (external_source / 'A.TXT').write_bytes(b'external source')
    external = root / 'external.iso'
    run('xorriso', '-as', 'mkisofs', '--norock', '-o', str(external), str(external_source))
    preview(external, 'A.TXT', b'external source')
    ok('add', archivePath=str(external), sources=[str(extra)])
    assert external_read(external, '/added.txt') == b'new member'
    ok('delete', archivePath=str(external), entryPaths=['A.TXT', 'added.txt'])
    assert not listing(external)
print(f'PASS one optical smoke: ISO/Joliet filesystem operations, raw BIN/CUE, independent ISO tools, streams and preservation ({checks} ABI checks)')
