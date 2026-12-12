# -*- coding: utf-8 -*-
"""Apply the round-1 training patch to the original v2 train.py.

Reproduces, byte for byte, the patched train.py that ran on Colab for the
jieqi piece14 round-1 experiment. Each replacement asserts that its target
occurs exactly once, so a drifted original fails loudly instead of being
patched halfway.

What the patch changes (and nothing else):
  1. Label order. torchvision ImageFolder indexes class dirs alphabetically
     (black_a=0 ... red_R=13) while class_map.json orders the classes as
     R N B A K C P r n b a k c p. make_dataset() remaps the targets so that
     label i always means classes[i]; a guard checks the per-class counts
     against dataset_config.json before training starts.
  2. Logging asked for in round 1: per-epoch train loss, val macro F1 and
     timing; best and last weights; a resumable checkpoint every epoch.
  3. Test is inferred exactly once, after the model is fixed by val, and the
     probabilities are saved (test_probs.npz) for every later analysis.
  4. A fixed random seed.
Model, augmentation, loss, optimizer, scheduler, val-based selection and
early stopping are untouched.

Usage:
  python apply_train_patch.py --orig <path to v2 scripts/train.py> --out <dir>
Writes <dir>/train.py.orig, train.py and train.py.diff (all LF) and prints
their SHA256. Expected for round 1:
  orig    72e191b51599157753bf9e49a374d58aed3a1e890087866cab66dfa9239a25d6
  patched acb97d5dcbcc30a3f4d4d6ce9719dba40077ba0e93e0729ee852b164d3ee6d38
  diff    265c8d2374babcee0cdfdd5b9f7518738aba3b482489cabc462e3fe733aacb59
"""
import argparse
import difflib
import hashlib
from pathlib import Path

NEW_FUNCS = '''

def make_dataset(root, tf, classes, cdir):
    """ImageFolder with targets remapped so that label i always means classes[i] (class_map.json)."""
    ds = datasets.ImageFolder(str(root), transform=tf)
    dir_to_cls = {v: k for k, v in cdir.items()}
    assert set(ds.classes) == set(dir_to_cls), f'class dirs mismatch in {root}: {ds.classes}'
    # ImageFolder indexes class dirs alphabetically (black_a=0 ... red_R=13); remap to class_map order.
    remap = {ds.class_to_idx[d]: classes.index(dir_to_cls[d]) for d in ds.classes}
    ds.samples = [(p, remap[t]) for p, t in ds.samples]
    ds.targets = [t for _, t in ds.samples]
    ds.classes = [cdir[c] for c in classes]
    ds.class_to_idx = {d: i for i, d in enumerate(ds.classes)}
    assert all(Path(p).parent.name == ds.classes[t] for p, t in ds.samples), str(root)
    return ds


def predict_probs(model, loader, device):
    """One ordered pass: softmax probabilities, labels, source paths."""
    model.eval()
    probs, ys = [], []
    with torch.no_grad():
        for x, y in loader:
            probs.append(torch.softmax(model(x.to(device)), 1).cpu().numpy())
            ys.append(y.numpy())
    return np.concatenate(probs), np.concatenate(ys), [p for p, _ in loader.dataset.samples]
'''

GUARD = '''
    # guard: per-class label counts must equal dataset_config.json (also proves label order)
    for sp, ds in dsets.items():
        got = [sum(1 for _, t in ds.samples if t == i) for i in range(len(classes))]
        want = [cfg['split_counts'][sp][c] for c in classes]
        print(sp, 'per-class', dict(zip(classes, got)), flush=True)
        assert got == want, f'{sp} label counts differ from dataset_config.json: {got} vs {want}'
'''

NEW_TAIL = '''    best_acc, best_state, bad, best_ep = -1.0, None, 0, 0
    history, start_ep = [], 0
    if args.resume:
        ck = torch.load(args.resume, map_location='cpu', weights_only=False)
        if ck.get('finished') and (out / 'eval.json').exists():
            print(f'checkpoint {args.resume} is finished and evaluated; nothing to do', flush=True)
            return
        model.load_state_dict(ck['model'])
        optimizer.load_state_dict(ck['optimizer'])
        sched.load_state_dict(ck['scheduler'])
        start_ep, best_acc, best_ep, bad, history = ck['epoch'], ck['best_acc'], ck['best_epoch'], ck['bad'], ck['history']
        random.setstate(ck['rng']['py']); np.random.set_state(ck['rng']['np'])
        torch.set_rng_state(ck['rng']['torch_cpu'])
        if torch.cuda.is_available() and ck['rng'].get('torch_cuda') is not None:
            torch.cuda.set_rng_state_all(ck['rng']['torch_cuda'])
        if ck.get('finished'):
            start_ep = args.epochs      # training was complete; only the final test pass is missing
        print(f'resumed from {args.resume}: next epoch {start_ep + 1}, best_epoch {best_ep}, best_val_acc {best_acc:.4f}', flush=True)

    def mirror(*names):
        if not args.mirror_dir:
            return
        try:
            os.makedirs(args.mirror_dir, exist_ok=True)
            for n in names:
                shutil.copy2(out / n, Path(args.mirror_dir) / n)
        except OSError as e:
            print(f'WARNING mirror to {args.mirror_dir} failed: {e}', flush=True)

    def save_ckpt(epoch, finished):
        ck = {'epoch': epoch, 'model': model.state_dict(), 'optimizer': optimizer.state_dict(),
              'scheduler': sched.state_dict(), 'best_acc': best_acc, 'best_epoch': best_ep, 'bad': bad,
              'history': history, 'classes': classes, 'args': vars(args), 'finished': finished,
              'rng': {'py': random.getstate(), 'np': np.random.get_state(),
                      'torch_cpu': torch.get_rng_state(),
                      'torch_cuda': torch.cuda.get_rng_state_all() if torch.cuda.is_available() else None}}
        last, prev, tmp = out / 'ckpt_last.pt', out / 'ckpt_prev.pt', out / 'ckpt_last.pt.tmp'
        torch.save(ck, tmp)
        if last.exists():
            os.replace(last, prev)
        os.replace(tmp, last)

    for ep in range(start_ep, args.epochs):
        t0 = time.time(); lr_now = optimizer.param_groups[0]['lr']
        tl, tr_acc, _, _ = run_epoch(model, loaders['train'], criterion, optimizer, device, True)
        vl, va, vy, vp = run_epoch(model, loaders['val'], criterion, optimizer, device, False)
        sched.step()
        vf1 = float(f1_score(vy, vp, labels=range(len(classes)), average='macro', zero_division=0))
        history.append({'epoch': ep + 1, 'train_loss': tl, 'train_acc': tr_acc, 'val_loss': vl,
                        'val_acc': va, 'val_macro_f1': vf1, 'lr': lr_now,
                        'epoch_seconds': round(time.time() - t0, 2)})
        print(f"ep{ep+1:02d} train_loss={tl:.4f} train_acc={tr_acc:.4f} val_loss={vl:.4f} "
              f"val_acc={va:.4f} val_macroF1={vf1:.4f} {time.time()-t0:.1f}s", flush=True)
        if va > best_acc:                      # model selection: val accuracy only
            best_acc, bad, best_ep = va, 0, ep + 1
            best_state = copy.deepcopy(model.state_dict())
            torch.save(best_state, out / 'best.pth')
        else:
            bad += 1
        save_ckpt(ep + 1, finished=(bad >= args.patience) or (ep + 1 == args.epochs))
        with open(out / 'metrics.csv', 'w', newline='', encoding='utf-8') as fh:
            w = csv.DictWriter(fh, fieldnames=list(history[0].keys())); w.writeheader(); w.writerows(history)
        json.dump(history, open(out / 'history.json', 'w', encoding='utf-8'), ensure_ascii=False, indent=1)
        mirror('ckpt_last.pt', 'best.pth', 'metrics.csv', 'history.json')
        if bad >= args.patience:
            print('early stop', flush=True); break
    if best_state is None:                     # resumed run: best weights live in best.pth
        best_state = torch.load(out / 'best.pth', map_location='cpu')
    torch.save(model.state_dict(), out / 'last.pth')   # final (last trained epoch) weights
    model.load_state_dict(best_state)                  # fixed by val before test is touched

    # test evaluation: exactly one pass, after the model has been fixed by val
    tprob, ty, tpaths = predict_probs(model, loaders['test'], device)
    tpred = tprob.argmax(1); ta = float((tpred == ty).mean())
    np.savez(out / 'test_probs.npz', probs=tprob, labels=ty, preds=tpred,
             paths=np.array([str(Path(p).relative_to(data)) for p in tpaths]), classes=np.array(classes))
    from sklearn.metrics import confusion_matrix, classification_report
    cm = confusion_matrix(ty, tpred, labels=range(len(classes)))
    cls_report = classification_report(ty, tpred, labels=range(len(classes)),
                                       target_names=classes, output_dict=True, zero_division=0)
    json.dump({'test_acc': ta, 'confusion_matrix': cm.tolist(), 'report': cls_report,
               'history': history, 'params': n_params, 'classes': classes,
               'label_order': 'class_map.json order (ImageFolder alphabetical order remapped)',
               'best_epoch': best_ep, 'epochs_run': len(history), 'best_val_acc': best_acc,
               'train_seconds': round(sum(h['epoch_seconds'] for h in history), 2),
               'args': vars(args), 'seed': args.seed},
              open(out / 'eval.json', 'w', encoding='utf-8'), ensure_ascii=False, indent=2)
    mirror('last.pth', 'eval.json', 'test_probs.npz')
    print(f'TEST acc={ta:.4f} best_epoch={best_ep} best_val_acc={best_acc:.4f} epochs={len(history)}', flush=True)
    print('saved', out / 'best.pth', out / 'last.pth', out / 'eval.json', flush=True)'''


def apply(orig_text):
    s = orig_text

    def rep(old, new):
        nonlocal s
        assert s.count(old) == 1, ('patch target count', s.count(old), old[:70])
        s = s.replace(old, new)

    rep("import argparse, json, time, copy\n", "import argparse, csv, json, os, random, shutil, time, copy\n")
    rep("\n\ndef run_epoch(model, loader, criterion, optimizer, device, train=True):\n",
        NEW_FUNCS + "\n\ndef run_epoch(model, loader, criterion, optimizer, device, train=True):\n")
    rep("    ap.add_argument('--patience', type=int, default=8)\n",
        "    ap.add_argument('--patience', type=int, default=8)\n"
        "    ap.add_argument('--seed', type=int, default=0)\n"
        "    ap.add_argument('--resume', default='')\n"
        "    ap.add_argument('--mirror_dir', default='')\n")
    rep("    args = ap.parse_args()\n",
        "    args = ap.parse_args()\n"
        "    from sklearn.metrics import f1_score\n"
        "    torch.manual_seed(args.seed); np.random.seed(args.seed); random.seed(args.seed)\n")
    rep("        dsets[sp] = datasets.ImageFolder(str(data / sp), transform=tf)\n",
        "        dsets[sp] = make_dataset(data / sp, tf, classes, cdir)\n")
    rep("pin_memory=True) for sp in dsets}\n", "pin_memory=True) for sp in dsets}\n" + GUARD)

    lines = s.split('\n')
    i0 = [i for i, l in enumerate(lines) if l.rstrip() == "    best_acc, best_state, bad = -1, None, 0"]
    i1 = [i for i, l in enumerate(lines) if l.rstrip() == "    print('saved', out / 'best.pth', out / 'eval.json')"]
    assert len(i0) == 1 and len(i1) == 1 and i0[0] < i1[0], (i0, i1)
    s = '\n'.join(lines[:i0[0]] + NEW_TAIL.split('\n') + lines[i1[0] + 1:])
    return s


def sha(t):
    return hashlib.sha256(t.encode('utf-8')).hexdigest()


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--orig', required=True, help='original v2 scripts/train.py')
    ap.add_argument('--out', required=True, help='directory for train.py.orig / train.py / train.py.diff')
    a = ap.parse_args()
    orig = Path(a.orig).read_text(encoding='utf-8').replace('\r\n', '\n')
    new = apply(orig)
    compile(new, 'train.py', 'exec')
    diff = '\n'.join(difflib.unified_diff(orig.splitlines(), new.splitlines(),
                                          'train.py.orig', 'train.py', lineterm='', n=1)) + '\n'
    out = Path(a.out)
    out.mkdir(parents=True, exist_ok=True)
    for name, text in (('train.py.orig', orig), ('train.py', new), ('train.py.diff', diff)):
        (out / name).write_bytes(text.encode('utf-8'))
        print('%-14s sha256 %s  lines %d' % (name, sha(text), len(text.splitlines())))


if __name__ == '__main__':
    main()
