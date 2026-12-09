"""PitCrew Voice Lab: turn a player's own recordings into a Piper voice, on the player's own graphics card.

PitCrew writes this file into %LOCALAPPDATA%\\PitCrew\\VoiceLab and runs it with the Python it set up there (uv, torch
with CUDA, piper-tts[train]). The app reads what happens from one line of JSON per event on stdout and from
<work>\\status.json, so it can show progress and pick up after a restart.

    python voicelab.py check
    python voicelab.py prepare --work W --recordings R --list L.csv
    python voicelab.py train   --work W --base B.ckpt --espeak nl [--steps 6000] [--batch 16]
    python voicelab.py sample  --work W --text "..." --out sample.wav
    python voicelab.py export  --work W --out V.onnx

Training stops cleanly when <work>\\stop exists (the app creates it for "pause", and when a game starts). The next
train picks up from the last checkpoint. The base checkpoint is a single-speaker medium Piper voice; PitCrew uses the
LJ Speech one (public domain, trained from scratch) for every language, since fine-tuning works across languages.

The code of piper-tts is GPL-3.0 and is downloaded separately; this script only calls it.
"""
import argparse
import csv
import glob
import json
import os
import sys
import time
import wave

SAMPLE_RATE = 22050
SAVE_EVERY = 2000               # steps between checkpoints (850 MB each, overwritten): resume point and test lines

if os.name == 'nt':
    # Piper's checkpoints were saved on Linux and hold paths (the training settings) as PosixPath, which Windows cannot
    # make. Read them as Windows paths: they are not used, only unpickled.
    import pathlib
    pathlib.PosixPath = pathlib.WindowsPath


def emit(**event):
    """One event for PitCrew, one line of JSON."""
    print(json.dumps(event, ensure_ascii=False), flush=True)


def write_status(work, **status):
    status['updated'] = time.time()
    path = os.path.join(work, 'status.json')
    with open(path + '.tmp', 'w', encoding='utf-8') as f:
        json.dump(status, f, ensure_ascii=False)
    os.replace(path + '.tmp', path)


# --------------------------------------------------------------------------------------------------------------------
# check: is there a graphics card torch can train on
# --------------------------------------------------------------------------------------------------------------------

def cmd_check(_args):
    import torch
    info = {'event': 'check', 'torch': torch.__version__, 'cuda': torch.cuda.is_available()}
    if info['cuda']:
        props = torch.cuda.get_device_properties(0)
        info['gpu'] = props.name
        info['vram_gb'] = round(props.total_memory / 1024 ** 3, 1)
    emit(**info)


# --------------------------------------------------------------------------------------------------------------------
# prepare: recordings -> dataset (trimmed, levelled, 22050 Hz mono) + metadata.csv
# --------------------------------------------------------------------------------------------------------------------

def read_list(path):
    rows = []
    with open(path, encoding='utf-8') as f:
        for line in f:
            line = line.rstrip('\r\n')
            if '|' in line:
                rid, text = line.split('|', 1)
                rows.append((rid.strip(), text.strip()))
    return rows


def cmd_prepare(args):
    import numpy as np
    import librosa
    import soundfile

    out_dir = os.path.join(args.work, 'dataset', 'wav')
    os.makedirs(out_dir, exist_ok=True)
    rows = read_list(args.list)
    kept, seconds = [], 0.0
    for i, (rid, text) in enumerate(rows):
        src = os.path.join(args.recordings, rid + '.wav')
        if not os.path.isfile(src):
            continue
        audio, _ = librosa.load(src, sr=SAMPLE_RATE, mono=True)
        audio, _ = librosa.effects.trim(audio, top_db=40)
        if len(audio) < SAMPLE_RATE * 0.3:
            continue                                      # an empty or cut-off take
        peak = float(np.max(np.abs(audio))) or 1.0
        audio = audio * (0.89 / peak)                     # -1 dB, the same level for every take
        pad = np.zeros(int(SAMPLE_RATE * 0.1), dtype=audio.dtype)
        audio = np.concatenate([pad, audio, pad])
        soundfile.write(os.path.join(out_dir, rid + '.wav'), audio, SAMPLE_RATE, subtype='PCM_16')
        kept.append((rid, text))
        seconds += len(audio) / SAMPLE_RATE
        if i % 25 == 0:
            emit(event='prepare', done=i + 1, total=len(rows))
    with open(os.path.join(args.work, 'dataset', 'metadata.csv'), 'w', encoding='utf-8', newline='\n') as f:
        for rid, text in kept:
            f.write(f'{rid}.wav|{text}\n')
    emit(event='prepared', lines=len(kept), minutes=round(seconds / 60, 1))


# --------------------------------------------------------------------------------------------------------------------
# train
# --------------------------------------------------------------------------------------------------------------------

def install_monotonic_align():
    """piper-tts ships the alignment as Cython source; on Windows there is usually no compiler. A numba version of the
    same function goes where piper imports it from (monotonic_align/monotonic_align/core)."""
    import importlib.util
    # Found without importing it: its __init__ imports the very module this puts in place.
    spec = importlib.util.find_spec('piper.train.vits.monotonic_align')
    target_dir = os.path.join(os.path.dirname(spec.origin), 'monotonic_align')
    target = os.path.join(target_dir, 'core.py')
    here = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'monotonic_align_core.py')
    os.makedirs(target_dir, exist_ok=True)
    if not glob.glob(os.path.join(target_dir, 'core*.pyd')) and not os.path.isfile(target):
        with open(here, encoding='utf-8') as src, open(target, 'w', encoding='utf-8') as dst:
            dst.write(src.read())
        open(os.path.join(target_dir, '__init__.py'), 'a').close()


def last_checkpoint(work):
    """The newest checkpoint of this training: Lightning's last.ckpt, or the one saved when it paused mid-epoch."""
    found = glob.glob(os.path.join(work, 'lightning_logs', 'version_*', 'checkpoints', 'last.ckpt'))
    found += glob.glob(os.path.join(work, 'checkpoints', 'latest.ckpt'))
    found += glob.glob(os.path.join(work, 'pause.ckpt'))
    return max(found, key=os.path.getmtime) if found else None


def checkpoint_step(path):
    import torch
    return int(torch.load(path, map_location='cpu', weights_only=False).get('global_step', 0))


def cmd_train(args):
    """Fine-tune: the first time the model starts from the base voice's weights (only the weights: its trainer state
    comes from an older Lightning and is not needed); after a pause it resumes from its own last checkpoint."""
    install_monotonic_align()
    import torch
    from lightning.pytorch.callbacks import Callback, ModelCheckpoint
    from piper.train.__main__ import VitsLightningCLI
    from piper.train.vits.dataset import VitsDataModule
    from piper.train.vits.lightning import VitsModel

    work = os.path.abspath(args.work)
    stop_file = os.path.join(work, 'stop')
    if os.path.exists(stop_file):
        os.remove(stop_file)
    resume = last_checkpoint(work)
    plan = os.path.join(work, 'train.json')
    if resume and os.path.isfile(plan):
        with open(plan, encoding='utf-8') as f:
            total = json.load(f)['target_step']
    else:
        resume = None
        total = args.steps
        with open(plan, 'w', encoding='utf-8') as f:
            json.dump({'target_step': total, 'espeak': args.espeak}, f)
    start_step = checkpoint_step(resume) if resume else 0
    if resume and start_step >= total:
        # Finished, and the player wants more: another third, from where it is.
        total = start_step + max(1, args.steps // 3)
        with open(plan, 'w', encoding='utf-8') as f:
            json.dump({'target_step': total, 'espeak': args.espeak}, f)

    class Progress(Callback):
        def __init__(self):
            self.started = time.time()
            self.first_step = None
            self.last_sample = -1

        def on_train_batch_end(self, trainer, pl_module, outputs, batch, batch_idx):
            step = trainer.global_step
            if self.first_step is None:
                self.first_step = step
                self.started = time.time()
            rate = (time.time() - self.started) / max(1, step - self.first_step)
            eta = int(rate * max(0, total - step))
            if step % 10 == 0:
                write_status(work, state='training', step=step, total=total, epoch=trainer.current_epoch, eta_s=eta)
                emit(event='step', step=step, total=total, eta_s=eta)
            if step >= total or os.path.exists(stop_file):
                trainer.should_stop = True
            if step > 0 and step % SAVE_EVERY == 0 and step != self.last_sample:
                self.last_sample = step
                emit(event='milestone', step=step, total=total)

    progress = Progress()
    # Only the newest checkpoint (850 MB each), overwritten every SAVE_EVERY steps: piper's own setting keeps the best
    # five by two measures, and one of them (val_mos) needs a quality model that is not there, which stops the training
    # after the first epoch. (save_top_k=0 with save_last saves nothing until the end: no resume after a crash.)
    keep_last = ModelCheckpoint(dirpath=os.path.join(work, 'checkpoints'), filename='latest', save_top_k=1,
                                every_n_train_steps=SAVE_EVERY, enable_version_counter=False)
    # Measured on an RTX 3070 Ti (8 GB), 29 Oct 2026: batch 16 overflows the video memory into shared memory and runs
    # at 0.2 batches a second; batch 8 fits and runs at 2.3. So the batch follows the card.
    batch = args.batch
    if not batch and torch.cuda.is_available():
        vram = torch.cuda.get_device_properties(0).total_memory / 1024 ** 3
        batch = 16 if vram >= 11 else 8 if vram >= 7 else 4
    batch = batch or 8
    cli_args = [
        '--data.voice_name', 'pitcrew',
        '--data.csv_path', os.path.join(work, 'dataset', 'metadata.csv'),
        '--data.audio_dir', os.path.join(work, 'dataset', 'wav'),
        '--model.sample_rate', str(SAMPLE_RATE),
        '--data.espeak_voice', args.espeak,
        '--data.cache_dir', os.path.join(work, 'cache'),
        '--data.config_path', os.path.join(work, 'config.json'),
        '--data.batch_size', str(batch),
        '--data.num_workers', '0',
        '--trainer.default_root_dir', work,
        '--trainer.precision', '32',
        '--trainer.log_every_n_steps', '50',
        '--trainer.enable_progress_bar', 'false',   # PitCrew reads the JSON lines; the bar would garble them
    ]
    write_status(work, state='starting', step=start_step, total=total)
    emit(event='training', resume=bool(resume), step=start_step, total=total, batch=batch)
    sys.argv = sys.argv[:1]   # LightningCLI reads only args=
    try:
        cli = VitsLightningCLI(VitsModel, VitsDataModule, args=cli_args, run=False,
                               trainer_defaults={'max_epochs': -1, 'callbacks': [keep_last, progress]})
        if resume:
            cli.trainer.fit(cli.model, datamodule=cli.datamodule, ckpt_path=resume)
        else:
            # Checkpoints from the piper-checkpoints collection, downloaded by PitCrew over https with a fixed size.
            base = torch.load(args.base, map_location='cpu', weights_only=False)
            missing, unexpected = cli.model.load_state_dict(base['state_dict'], strict=False)
            emit(event='base_loaded', missing=len(missing), unexpected=len(unexpected))
            del base
            cli.trainer.fit(cli.model, datamodule=cli.datamodule)
        # A pause mid-epoch: Lightning saved nothing since the last epoch, so keep where it is now.
        if cli.trainer.global_step < total:
            cli.trainer.save_checkpoint(os.path.join(work, 'pause.ckpt'))
    except torch.cuda.OutOfMemoryError:
        write_status(work, state='out_of_memory')
        emit(event='error', reason='out_of_memory')
        sys.exit(3)
    step = cli.trainer.global_step
    finished = step >= total
    write_status(work, state='finished' if finished else 'paused', step=step, total=total)
    emit(event='finished' if finished else 'paused', step=step, total=total)


# --------------------------------------------------------------------------------------------------------------------
# export + sample
# --------------------------------------------------------------------------------------------------------------------

def export_onnx(work, out_path, name=None):
    import subprocess
    ckpt = last_checkpoint(work)
    if not ckpt:
        emit(event='error', reason='no_checkpoint')
        sys.exit(2)
    os.makedirs(os.path.dirname(os.path.abspath(out_path)), exist_ok=True)
    subprocess.run([sys.executable, '-m', 'piper.train.export_onnx', '--checkpoint', ckpt, '--output-file', out_path],
                   check=True, stdout=subprocess.DEVNULL)
    with open(os.path.join(work, 'config.json'), encoding='utf-8') as f:
        config = json.load(f)
    # piper's default map lists five diphthongs (aɪ, aʊ, ...) that are only used with vowel_clusters, which this
    # training leaves off: every id it learned is one codepoint. PitCrew's engine (sherpa-onnx) reads only single
    # codepoints and refuses a map with longer entries, so the unused ones go.
    if not config.get('vowel_clusters'):
        config['phoneme_id_map'] = {k: v for k, v in config['phoneme_id_map'].items() if len(k) == 1}
        config.pop('vowel_clusters', None)
    meta = config.setdefault('pitcrew', {})
    meta['trained_step'] = checkpoint_step(ckpt)
    if name:
        meta['name'] = name
    with open(out_path + '.json', 'w', encoding='utf-8') as f:
        json.dump(config, f, ensure_ascii=False, indent=2)
    return out_path


def cmd_export(args):
    out = export_onnx(args.work, args.out, args.name)
    emit(event='exported', path=out, mb=round(os.path.getsize(out) / 1024 ** 2, 1))


def cmd_sample(args):
    """A test line from the voice as it is now: export to a temporary model and speak with it."""
    from piper import PiperVoice
    model = os.path.join(args.work, 'sample', 'current.onnx')
    export_onnx(args.work, model)
    voice = PiperVoice.load(model)
    with wave.open(args.out, 'wb') as wav:
        voice.synthesize_wav(args.text, wav)
    emit(event='sample', path=args.out)


def main():
    parser = argparse.ArgumentParser()
    sub = parser.add_subparsers(dest='cmd', required=True)
    sub.add_parser('check')
    p = sub.add_parser('prepare')
    p.add_argument('--work', required=True)
    p.add_argument('--recordings', required=True)
    p.add_argument('--list', required=True)
    p = sub.add_parser('train')
    p.add_argument('--work', required=True)
    p.add_argument('--base', required=True)
    p.add_argument('--espeak', required=True)
    p.add_argument('--steps', type=int, default=6000)
    p.add_argument('--batch', type=int, default=0)   # 0: by the video memory
    p = sub.add_parser('sample')
    p.add_argument('--work', required=True)
    p.add_argument('--text', required=True)
    p.add_argument('--out', required=True)
    p = sub.add_parser('export')
    p.add_argument('--work', required=True)
    p.add_argument('--out', required=True)
    p.add_argument('--name')
    args = parser.parse_args()
    {'check': cmd_check, 'prepare': cmd_prepare, 'train': cmd_train, 'sample': cmd_sample,
     'export': cmd_export}[args.cmd](args)


if __name__ == '__main__':
    sys.stdout.reconfigure(encoding='utf-8')
    main()
