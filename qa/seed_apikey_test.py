#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""API Key 越权矩阵测试的钥匙播种/清理（测完必删，勿留库）。
用法：
  python seed_apikey_test.py seed    # 插入测试 Key，明文写入 _apikey_test.json
  python seed_apikey_test.py clean   # 删除测试 Key + 明文文件
只往 QA_alpha(uid=38) 和 admin(uid=1) 名下插，全部带【测试】命名便于兜底清理。
"""
import hashlib
import json
import os
import secrets
import sqlite3
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
DB = os.path.join(HERE, '..', 'CheckinApp', 'Data', 'checkin.db')
OUT = os.path.join(HERE, '_apikey_test.json')
MARK = '【测试】'

# name -> (uid, access, modules_json, is_admin, revoked)
SPEC = {
    'read':    (38, 'read',      '["schedule.use","memo.use"]', 0, 0),
    'rw':      (38, 'readwrite', '["schedule.use","memo.use"]', 0, 0),
    'scoped':  (38, 'readwrite', '["memo.use"]',                0, 0),
    'admin':   (1,  'readwrite', '[]',                          1, 0),
    'revoked': (38, 'readwrite', '["schedule.use"]',            0, 1),
}


def hash_of(raw: str) -> str:
    return hashlib.sha256(raw.encode('utf-8')).hexdigest()


def seed():
    db = sqlite3.connect(DB)
    plains = {}
    for tag, (uid, access, mods, is_admin, revoked) in SPEC.items():
        raw = 'cka1_' + secrets.token_urlsafe(32)
        plains[tag] = raw
        db.execute(
            'INSERT INTO ApiKeys (UserId, Name, TokenHash, Access, Modules, IsAdmin, CreatedAt, LastUsedAt, Revoked, ExpiresAt)'
            ' VALUES (?,?,?,?,?,?,datetime(\'now\'),NULL,?,NULL)',
            (uid, MARK + tag, hash_of(raw), access, mods, is_admin, revoked),
        )
    db.commit()
    db.close()
    with open(OUT, 'w', encoding='utf-8') as f:
        json.dump(plains, f, ensure_ascii=False, indent=2)
    print('seeded 5 test keys ->', OUT)


def clean():
    db = sqlite3.connect(DB)
    cur = db.execute('DELETE FROM ApiKeys WHERE Name LIKE ?', (MARK + '%',))
    db.commit()
    print('deleted', cur.rowcount, 'test keys')
    db.close()
    if os.path.exists(OUT):
        os.remove(OUT)
        print('removed', OUT)


if __name__ == '__main__':
    cmd = sys.argv[1] if len(sys.argv) > 1 else 'seed'
    {'seed': seed, 'clean': clean}[cmd]()
