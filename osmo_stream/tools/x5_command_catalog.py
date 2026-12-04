"""Generate a candidate name catalog. Does not connect to any device."""
import argparse
import csv
import json
from pathlib import Path
import re


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--camera', type=Path, required=True)
    p.add_argument('--gimbal', type=Path, required=True)
    p.add_argument('--report', type=Path, required=True)
    p.add_argument('--out', type=Path, required=True)
    args = p.parse_args()
    report = json.loads(args.report.read_text(encoding='utf-8'))
    reads = {r['cmd']: r for r in report.get('reads', [])}
    writes = {r['cmd']: r for r in report.get('writes', [])}
    pushes = {'/'.join(k.split('/')[1:]): v for k,v in report['baseline'].items()}
    with args.out.open('w', encoding='utf-8-sig', newline='') as out:
        writer = csv.writer(out)
        writer.writerow(['command', 'community name', 'validation', 'request payload hex', 'reply payload hex', 'restored'])
        for group, source in [(2, args.camera), (4, args.gimbal)]:
            table = source.read_text(encoding='utf-8').split('_UART_CMD_TEXT = {',1)[1].split('}',1)[0]
            for code,name in re.findall(r"\[0x([0-9a-fA-F]+)\]\s*=\s*'([^']+)'",table):
                k = f'{group:02X}/{int(code,16):02X}'
                row = reads.get(k) or writes.get(k)
                if k in reads:
                    reply = row['reply']
                    status = ('query unconfirmed' if not reply else
                              'query replied' if reply.startswith('00') else f'query error 0x{reply[:2].upper()}')
                elif k in writes:
                    status = 'change verified' if row.get('verified') else 'change unconfirmed'
                else:
                    status = 'push observed' if k in pushes else 'candidate only; not exercised'
                writer.writerow([k,name,status,(row or {}).get('tx',(row or {}).get('payload','')),
                                 (row or {}).get('reply',''),(row or {}).get('restored','')])

if __name__ == '__main__':
    main()
