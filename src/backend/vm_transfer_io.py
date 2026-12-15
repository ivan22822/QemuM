"""Shared Windows source leases and cancellable transfer commands."""
from contextlib import contextmanager, ExitStack
import ctypes
import json
from ctypes import wintypes
import os
from pathlib import Path
import subprocess
import time


@contextmanager
def readers(paths):
    """Allow other readers (qemu-img/VBoxManage), deny writes and deletion."""
    with ExitStack() as stack:
        if os.name == 'nt':
            api = ctypes.WinDLL('kernel32', use_last_error=True)
            api.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                                        wintypes.LPVOID, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
            api.CreateFileW.restype = wintypes.HANDLE
            api.CloseHandle.argtypes = [wintypes.HANDLE]
            for path in paths:
                handle = api.CreateFileW(str(path), 0x80000000, 1, None, 3, 0x80, None)
                if handle == wintypes.HANDLE(-1).value:
                    raise ValueError('Источник занят или недоступен. Полностью выключи ВМ: ' + str(path))
                stack.callback(api.CloseHandle, handle)
        yield


def registrations(root):
    """Inactive registrations still own paths, MAC addresses and ports."""
    from vm_storage import safe_file
    import vm
    for suffix in ('.json', '.json.disabled'):
        for path in root.glob('*'+suffix):
            name = path.name[:-len(suffix)]
            if vm.valid_name(name):
                safe_file(path)
                yield name, json.loads(path.read_text(encoding='utf-8-sig'))


def run(command, cancelled, timeout=7200):
    if cancelled():
        raise InterruptedError("Операция отменена.")
    with subprocess.Popen(command,stdout=subprocess.PIPE,stderr=subprocess.PIPE,
                          creationflags=getattr(subprocess,'CREATE_NO_WINDOW',0)) as proc:
        deadline = time.monotonic()+timeout
        try:
            while True:
                try:
                    out, err = proc.communicate(timeout=.3)
                    break
                except subprocess.TimeoutExpired:
                    if cancelled():
                        raise InterruptedError('Перенос отменён.')
                    if time.monotonic() > deadline:
                        raise TimeoutError('Превышено время конвертации.')
        except BaseException:
            proc.kill()
            proc.communicate()
            raise
        if proc.returncode:
            raise ValueError(Path(command[0]).name+': '+err.decode('utf-8','replace')[-1200:])
        return out
