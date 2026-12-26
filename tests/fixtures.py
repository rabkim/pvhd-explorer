"""Synthetic data only. No user backups or third-party disk images required."""
import binascii
import struct
import uuid
from pathlib import Path


def put(a, off, fmt, *values):
    struct.pack_into('<' + fmt, a, off, *values)


def seal(a, at, size):
    put(a, at + 16, 'Q', size)
    put(a, at + 24, 'II', binascii.crc32(a[at:at+24]), binascii.crc32(a[at+32:at+32+size]))


def record(tag, length, number=1):
    b = bytearray(length)
    b[:4] = tag
    put(b, 4, 'IQ', length, number)
    return b


def tail(n):
    return b'\xff' * (n // 255) + bytes([n % 255])


def literal(data):
    return bytes([min(15, len(data)) << 4]) + (tail(len(data)-15) if len(data) >= 15 else b'') + data


def matches(block):
    """Frequent short LZ4 matches, then a short literal tail."""
    assert block % 32 == 0
    seed = bytes(range(32))
    token = b'\x8f' + seed[:8] + b'\x20\x00\x05'
    enc = b'\xff\x11' + seed + b'\x20\x00\x0d' + token*(block//32-3) + literal(seed)
    return enc, seed*(block//32)


def directory(entries, size):
    a = bytearray(size)
    for i, (ino, name, kind) in enumerate(entries):
        name = name.encode()
        if not i:
            pos = 0
        length = size-pos if i == len(entries)-1 else (len(name)+11) & ~3
        assert length >= 8+len(name)
        put(a, pos, 'IHBB', ino, length, len(name), kind)
        a[pos+8:pos+8+len(name)] = name
        pos += length
    return a


def filesystem(bs=4096, length=16 << 20, big=0, disk_block=524288, wide=True):
    """Small ext4 metadata and deterministic payloads. Extra data is generated separately."""
    a = bytearray(128*bs)
    inode_size = 256 if wide else 128
    put(a, 1024, 'II', 2048, length//bs)
    put(a, 1044, 'II', int(bs == 1024), bs.bit_length()-11)
    put(a, 1064, 'I', 2048)
    put(a, 1080, 'H', 0xef53)
    put(a, 1112, 'H', inode_size)
    put(a, 1120, 'I', 0x2c2 if wide else 0x42)
    a[1144:1152] = b'TestRoot'
    put(a, 1278, 'H', 64 if wide else 0)
    put(a, max(bs, 2048)+8, 'I', 5)

    def inode(number, data, at, isdir=False, size=None, logical=0, branch=False):
        pos = 5*bs+(number-1)*inode_size
        put(a, pos, 'H', 0x41ed if isdir else 0x81a4)
        sz = len(data) if size is None else size
        put(a, pos+4, 'I', sz)
        put(a, pos+16, 'I', 1700000000)
        put(a, pos+32, 'I', 0x80000)
        put(a, pos+40, 'HHHHI', 0xf30a, bool(sz), 4, int(branch), 0)
        if branch:
            put(a, pos+52, 'IIHH', 0, 27, 0, 0)
            pos = 27*bs-40
            put(a, pos+40, 'HHHHI', 0xf30a, 1, (bs-12)//12, 0, 0)
        if sz:
            span = len(data) if data else sz
            put(a, pos+52, 'IHHI', logical, (span+bs-1)//bs, 0, at)
        if data:
            a[at*bs:at*bs+len(data)] = data

    inode(2, directory([(2,'.',2),(2,'..',2),(3,'home',2)], bs), 16, True)
    inode(3, directory([(4,'demo',2)], bs), 17, True)
    if big:
        inode(4, directory([(5,'pattern.bin',1)], bs), 18, True)
        inode(5, b'', disk_block//bs, size=big)
        return a
    inode(4, directory([(5,'File',2),(6,'file',1),(6,'link',1),(7,'skip',7),
                        (8,'empty',1),(9,'данные.txt',1),(10,'.hidden',1),(11,'hole',1)],bs),18,True)
    inode(5, directory([(12,'note.txt',1)],bs),19,True)
    inode(6, b'short file',20)
    put(a, 5*bs+6*inode_size, 'H', 0xa1ff)
    inode(8,b'',0)
    inode(9,binary(),30,branch=True)
    inode(10,b'config',22)
    inode(11,b'tail',24,size=bs+4,logical=1)
    inode(12,b'child',25)
    return a


def binary():
    return b'demo\x00' * 17000


def fat32():
    b=bytearray(4096)
    b[82:90]=b'FAT32   '
    put(b,11,'HBHB',512,1,1,1)
    put(b,32,'III',120,1,0)
    put(b,44,'I',2)
    put(b,510,'H',0xaa55)
    put(b,520,'II',0xfffffff,0xfffffff)
    b[1024:1035]=b'README  TXT'
    put(b,1050,'HI',3,6)
    b[1536:1542]=b'Hello!'
    return b


def table(sector, starts, sizes, scheme):
    data = bytearray(34*sector)
    put(data,510,'H',0xaa55)
    if scheme=='mbr':
        for j,(offset,size) in enumerate(zip(starts,sizes)):
            p=446+j*16
            data[p+4]=0x83
            put(data,p+8,'II',offset//sector,size//sector)
    else:
        data[450]=0xee
        put(data,454,'II',1,min((starts[-1]+sizes[-1])//sector,0xffffffff))
        data[sector:sector+8]=b'EFI PART'
        put(data,sector+8,'II',0x10000,92)
        put(data,sector+24,'Q',1)
        put(data,sector+72,'QII',2,128,128)
        for j,(offset,size) in enumerate(zip(starts,sizes)):
            p=2*sector+j*128
            data[p:p+16]=uuid.UUID('0fc63daf-8483-4772-8e79-3d69d8477de4').bytes_le
            put(data,p+32,'QQ',offset//sector,(offset+size)//sector-1)
        put(data,sector+88,'I',binascii.crc32(data[2*sector:2*sector+16384]))
        put(data,sector+16,'I',binascii.crc32(data[sector:sector+92]))
    return data


def small_files(bs, volume, big, block, wide):
    """4096 files, 8 KiB each. Deliberately shuffled physical offsets."""
    a = filesystem(bs, volume, big, block, wide)
    a.extend(bytes(5*1024*1024-len(a)))
    put(a, 1024, 'I', 8192)
    put(a, 1064, 'I', 8192)
    a[96*bs:98*bs] = a[16*bs:18*bs]
    put(a, bs+8, 'I', 256)

    def ino(n, size, where, folder=False):
        pos = 1048576+(n-1)*256
        put(a, pos, 'H', 0x41ed if folder else 0x81a4)
        put(a, pos+4, 'I', size)
        put(a, pos+16, 'I', 1700000000)
        put(a, pos+32, 'I', 0x80000)
        put(a, pos+40, 'HHHHI', 0xf30a, 1, 4, 0, 0)
        put(a, pos+52, 'IHHI', 0, size//bs, 0, where)

    ino(2, bs, 96, True)
    ino(3, bs, 97, True)
    ino(4, 32*bs, 1024, True)
    for k in range(32):
        rows = [(5+j, 'test%04d.txt'%j, 1) for j in range(128*k, 128*(k+1))]
        a[(1024+k)*bs:(1025+k)*bs] = directory(rows, bs)
    for j in range(4096):
        ino(5+j, 8192, (6<<20)//bs+2*((j*2027)%4096))
    return a


def image(base, scheme='gpt', block=262144, bs=4096, sector=512, parts=3, big=0,
          stem='workstation', prefix='storage_e00', wide=True, many=False):
    base=Path(base)
    base.mkdir(exist_ok=True,parents=True)
    offset = 0 if scheme=='bare' else 2*1024*1024+sector
    volume = max(16*1024**2,big+(16 if many else 4)*block)
    if big:
        offset=8*block
    fat_at = offset+volume
    disk_size=fat_at+2*1024**2
    raw={}
    def write(pos,b):
        while b:
            number,local=divmod(pos,block)
            n=min(len(b),block-local)
            raw.setdefault(number,bytearray(block))[local:local+n]=b[:n]
            pos+=n
            b=b[n:]
    if scheme!='bare':
        write(0,table(sector,[offset,fat_at],[volume,1024**2],scheme))
        write(fat_at,fat32())
    if many:
        assert bs==4096 and block==524288 and big==32<<20
        write(offset,small_files(bs,volume,big,block,wide))
    else:
        write(offset,filesystem(bs,volume,big,block,wide))
    encoded,_=matches(block)
    if big:
        assert big % block == 0
        for j in range(big//block):
            raw[offset//block+(12 if many else 1)+j]=None
    pages={}
    layout=record(b'Pdi:',4096)
    extent=record(b'Pei:',8192)
    header=record(b'Ped:',4096)
    for a in (layout,extent,header):
        a[32:48]=b'test-identifier!'
    put(layout,80,'Q',disk_size//sector)
    put(layout,128,'II',sector,block)
    seal(layout,0,2016)
    seal(header,0,72)
    put(extent,96,'I',parts)
    put(extent,104,'II',sector,block)
    filename=(prefix+'.pbe').encode()
    extent[144:144+len(filename)]=filename
    streams=[bytearray(header) for _ in range(parts)]
    for j,(number,b) in enumerate(sorted(raw.items())):
        if b is None:
            payload,flags=encoded,64
        elif number==0 and scheme!='bare':
            keep=34
            bits=(block//sector+7)//8
            payload=literal(((1<<keep)-1).to_bytes(bits,'little')+b[:keep*sector])
            flags=112
        elif j%2:
            payload,flags=literal(b),64
        else:
            payload,flags=b,0
        length=(96+len(payload)+4095)&~4095
        rec=record(b'Pbd:',length,number+1)
        put(rec,32,'Q',number)
        put(rec,48,'I',flags)
        put(rec,92,'I',len(payload))
        rec[96:96+len(payload)]=payload
        seal(rec,0,64+len(payload))
        part=j*parts//len(raw)
        addr=sum(len(x) for x in streams[:part+1])
        streams[part]+=rec
        page_no,slot=divmod(number,1024)
        if page_no not in pages:
            page=record(b'Pea:',0x7000,page_no+1)
            put(page,36,'QI',page_no*1024,1024)
            page[52:52+24576]=b'\xff'*24576
            pages[page_no]=page
        put(pages[page_no],52+slot*24,'QQII',addr,2**64-1,length,2**32-1)
    for page in pages.values():
        seal(page,0,24596)
    put(extent,64,'Q',sum(len(p) for p in streams))
    seal(extent,0,7758)
    index=layout+record(b'Pdc:',4096)+extent+record(b'Ppi:',4096)+b''.join(pages.values())
    index+=record(b'Pae:',4096)
    for i,stream in enumerate(streams):
        (base/(prefix+('.p%02d'%i if i else '.pbe'))).write_bytes(stream)
    (base/(stem+'.pvhd')).write_bytes(index)
    (base/'Backup.pfi').write_bytes(b'VDa:\0'+(stem+'.pvhd').encode()+b'\0')
    return base/(stem+'.pvhd')
