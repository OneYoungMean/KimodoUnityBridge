import sys
from pathlib import Path
import numpy as np

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
from core.camera_alignment import (
    _camera_centers_from_rt,
    _detect_camera_shot_segments,
    _filter_camera_alignment_frames,
    repair_camera_track_for_shot_cuts,
)

def _camera_rt(frame_count, yaw_degrees=None, centers=None):
    yaw_degrees = np.zeros(frame_count) if yaw_degrees is None else np.asarray(yaw_degrees, dtype=float)
    centers = np.zeros((frame_count, 3)) if centers is None else np.asarray(centers, dtype=float)
    result = np.tile(np.eye(4), (frame_count, 1, 1))
    for index, yaw in enumerate(np.deg2rad(yaw_degrees)):
        c, s = np.cos(yaw), np.sin(yaw)
        c2w = np.array(((c, 0.0, s), (0.0, 1.0, 0.0), (-s, 0.0, c)))
        result[index, :3, :3] = c2w.T
        result[index, :3, 3] = -result[index, :3, :3] @ centers[index]
    return result

def test_terminal_flip_is_outlier_not_shot_cut():
    count = 24
    yaw = np.zeros(count); yaw[-2:] = 180.0
    rt = _camera_rt(count, yaw)
    segments = _detect_camera_shot_segments(rt)
    assert np.all(segments == 0)
    indices = np.arange(count)
    points = np.zeros((count, 6, 3))
    observations = np.zeros((count, 6, 2))
    filtered, _, _ = _filter_camera_alignment_frames(rt, indices, points, observations, segments)
    assert filtered[-1] < count - 1
    assert filtered.size >= 4

def test_persistent_jump_is_a_shot_boundary():
    count = 24
    yaw = np.zeros(count); yaw[12:] = 90.0
    centers = np.zeros((count, 3)); centers[12:, 0] = 2.0
    rt = _camera_rt(count, yaw, centers)
    segments = _detect_camera_shot_segments(rt, centers)
    assert np.array_equal(np.unique(segments), np.array([0, 1]))
    assert int(np.flatnonzero(np.diff(segments) != 0)[0] + 1) == 12

def test_repair_preserves_cut_and_freezes_tail():
    count = 24
    yaw = np.zeros(count); yaw[12:] = 90.0; yaw[-2:] = 180.0
    centers = np.zeros((count, 3)); centers[12:, 0] = 2.0
    rt = _camera_rt(count, yaw, centers)
    rotations = np.transpose(rt[:, :3, :3], (0, 2, 1))
    positions = _camera_centers_from_rt(rt)
    positions[12:, 0] = 2.0
    repaired_positions, repaired_rotations, segments = repair_camera_track_for_shot_cuts(rt, positions, rotations)
    assert segments[11] == 0 and segments[12] == 1
    assert np.allclose(repaired_positions[-1], repaired_positions[-3])
    assert np.allclose(repaired_rotations[-1], repaired_rotations[-3])
    assert np.allclose(repaired_positions[12], positions[12])

if __name__ == "__main__":
    for test in (test_terminal_flip_is_outlier_not_shot_cut,
                 test_persistent_jump_is_a_shot_boundary,
                 test_repair_preserves_cut_and_freezes_tail):
        test()
    print("camera shot repair tests: PASS")
