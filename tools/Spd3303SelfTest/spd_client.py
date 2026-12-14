# -*- coding: utf-8 -*-
"""SPD3303X-E VXI-11 SCPI 客户端（可复用）
用法:
    from spd_client import Spd
    with Spd('169.254.102.100') as d:
        print(d.ask('*IDN?').decode())
依赖: python-vxi11 (PYTHONPATH 指向含 vxi11 包的 site-packages) + 自带 xdrlib shim
"""
from vxi11 import rpc
import vxi11.vxi11 as V

ERR = {0:'noError',1:'syntax_error',3:'device_not_accessible',4:'invalid_parameter',
       5:'channel_not_established',6:'unknown_operation',8:'output_not_ready',
       11:'parameter_protected',15:'disconnect'}

class Spd:
    """SPD3303X-E 的最小 SCPI 客户端（VXI-11 core 通道，prog=395183@9009）"""
    def __init__(self, host, port=9009, timeout=5.0):
        self.host = host
        c = rpc.RawTCPClient(host, 395183, 1, port)
        c.packer = V.Packer()
        c.unpacker = V.Unpacker('')
        c.sock.settimeout(timeout)
        self.c = c
        resp = c.make_call(10, (0, 0, 0, b'inst0'),
                           c.packer.pack_create_link_parms,
                           c.unpacker.unpack_create_link_resp)
        err, self.lid, abort_port, self.max_recv = resp
        assert err == 0, f'create_link error={err}'

    def ask(self, cmd, read_flags=0, term_char=0):
        """查询：写命令后读响应，返回 bytes"""
        self.write(cmd)
        return self.read(read_flags, term_char)

    def write(self, cmd):
        if isinstance(cmd, str):
            cmd = cmd.encode('ascii')
        if not cmd.endswith(b'\n'):
            cmd += b'\n'
        w = self.c.make_call(11, (self.lid, 5000, 0, 0, cmd),
                             self.c.packer.pack_device_write_parms,
                             self.c.unpacker.unpack_device_write_resp)
        err, size = w
        if err != 0:
            raise IOError(f'device_write error={err} ({ERR.get(err,"?")})')
        return size

    def read(self, read_flags=0, term_char=0):
        """read_flags: 0=等EOI; 4=收到termChar即结束(term_char=10 即 \\n)"""
        r = self.c.make_call(12, (self.lid, 4096, 5000, 0, read_flags, term_char),
                             self.c.packer.pack_device_read_parms,
                             self.c.unpacker.unpack_device_read_resp)
        err, reason, data = r
        if err != 0:
            raise IOError(f'device_read error={err} ({ERR.get(err,"?")})')
        return data

    def close(self):
        try:
            self.c.make_call(23, self.lid, self.c.packer.pack_device_link, None)
        except Exception:
            pass
        self.c.close()

    def __enter__(self): return self
    def __exit__(self, *a): self.close()
