"""Score predictions against hand truth and report every required metric."""
import json
import sys


def load(p):
    return json.load(open(p, encoding='utf8'))


def main():
    preds = {p['file']: p for p in load(sys.argv[1])}
    truth = load(sys.argv[2])['images']

    st = dict(dark=0, dark_ok=0, dark_miss=0, dark_piece=0,
              side=0, side_ok=0,
              rev=0, rev_ok=0, rev_color=0,
              emp=0, emp_ok=0, emp_fp=0,
              cells=0, cells_ok=0, perfect=0, boards=0)
    per_board = []
    errors = []

    for name, tg in sorted(truth.items()):
        if name not in preds:
            print('MISSING prediction:', name)
            continue
        grid = preds[name]['grid']
        st['boards'] += 1
        board_ok = True
        board_err = []
        for r in range(10):
            for c in range(9):
                t, p = tg[r][c], grid[r][c]
                st['cells'] += 1
                ok = False
                if t in 'Xx':
                    st['dark'] += 1
                    if p in 'Xx':
                        st['dark_ok'] += 1
                        ok = True
                        st['side'] += 1
                        if p == t:
                            st['side_ok'] += 1
                    elif p == '.':
                        st['dark_miss'] += 1
                    else:
                        st['dark_piece'] += 1
                elif t == '.':
                    st['emp'] += 1
                    if p == '.':
                        st['emp_ok'] += 1
                        ok = True
                    else:
                        st['emp_fp'] += 1
                else:
                    st['rev'] += 1
                    if p == t:
                        st['rev_ok'] += 1
                        ok = True
                    if p.lower() == t.lower():
                        st['rev_color'] += 1
                if ok:
                    st['cells_ok'] += 1
                else:
                    board_ok = False
                    board_err.append((r, c, t, p))
        if board_ok:
            st['perfect'] += 1
        per_board.append((name, len(board_err), board_err))
        errors.extend((name, r, c, t, p) for r, c, t, p in board_err)

    d, rv, e, ce = st['dark'], st['rev'], st['emp'], st['cells']
    print(f"boards: {st['boards']}")
    print(f"dark  detect: {st['dark_ok']}/{d} = {st['dark_ok']/d*100:.1f}%  (miss {st['dark_miss']}, as-piece {st['dark_piece']})")
    print(f"dark  side  : {st['side_ok']}/{st['side']} = {st['side_ok']/st['side']*100:.1f}%  (of detected darks with a side label)")
    print(f"rev   id    : {st['rev_ok']}/{rv} = {st['rev_ok']/rv*100:.1f}%")
    print(f"rev   color : {st['rev_color']}/{rv} = {st['rev_color']/rv*100:.1f}%")
    print(f"empty       : {st['emp_ok']}/{e} = {st['emp_ok']/e*100:.1f}%  (false pos {st['emp_fp']})")
    print(f"cell  all   : {st['cells_ok']}/{ce} = {st['cells_ok']/ce*100:.1f}%")
    print(f"board perfect: {st['perfect']}/{st['boards']}")
    print()
    for name, n, _ in per_board:
        print(f'  {name[:32]:34s} errors {n:3d} / 90')
    print()
    print('first 40 errors (row, col, truth, pred):')
    for name, r, c, t, p in errors[:40]:
        print(f'  {name[10:19]} r{r}c{c}  {t} -> {p}')


if __name__ == '__main__':
    main()
