"""Align VGGT camera poses to the FlowHMR SMPL-H world.

The actor and VGGT spaces use a fixed shared yaw convention.  The solver does
not fit a global yaw: a global heading is not observable from a single moving
person and would let the alignment absorb trajectory or pose errors.  The
observed image points constrain translation and the per-frame camera centres;
the resulting actor space uses the SMPL-H/SMPL-X rest-pose pelvis XZ origin.
"""

from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path
from typing import Any

import numpy as np

CAMERA_ALIGNMENT_POLICY = "fixed_coordinate_basis_no_yaw_fit"


@dataclass(frozen=True)
class CameraWorldAlignment:
    """Fixed-basis transform mapping actor coordinates into VGGT world."""

    scale: float
    translation: np.ndarray
    median_observation_error_px: float
    frames_used: int
    observation_type: str = "bbox"
    camera_positions_vggt: np.ndarray | None = None
    camera_rotations_vggt: np.ndarray | None = None
    fit_iterations: int = 0
    trajectory_step_fraction: float = 0.0
    dense_observation_frames: int = 0
    camera_rotation_source: str = "vggt_raw"

    @property
    def actor_to_vggt(self) -> np.ndarray:
        result = np.eye(4, dtype=np.float64)
        result[:3, :3] = float(self.scale) * np.eye(3, dtype=np.float64)
        result[:3, 3] = np.asarray(self.translation, dtype=np.float64)
        return result

    @property
    def vggt_to_actor(self) -> np.ndarray:
        """Return the inverse similarity transform."""
        return np.linalg.inv(self.actor_to_vggt)


def _reconstruct_smplh_joints(data: Any) -> np.ndarray:
    if "local_joints_positions" not in data:
        raise ValueError("FlowHMR output has no local_joints_positions for camera alignment.")
    joints = np.asarray(data["local_joints_positions"], dtype=np.float64)
    if joints.ndim != 3 or joints.shape[2] != 3:
        raise ValueError(f"FlowHMR local_joints_positions must be [frames,joints,3], got {joints.shape}.")
    if "smooth_root_pos" not in data:
        raise ValueError("FlowHMR output has no smooth_root_pos for camera alignment.")
    smooth = np.asarray(data["smooth_root_pos"], dtype=np.float64)
    if smooth.shape != (joints.shape[0], 3):
        raise ValueError("FlowHMR smooth_root_pos does not match local_joints_positions.")
    joints = joints.copy()
    joints[:, :, 0] += smooth[:, None, 0]
    joints[:, :, 2] += smooth[:, None, 2]
    # FlowHMR's exported SMPL-H parameters use the same Y-up basis after the
    # mandatory 180-degree root conversion in save_fbx.
    joints = joints @ np.diag((-1.0, 1.0, -1.0))
    # FlowHMR stores trans as pelvis_world - pelvis_rest. In the saved NPZ,
    # trans has already been rotated 180 degrees around Y by save_fbx, whereas
    # pelvis_world remains in the pre-export basis. Undo that conversion to
    # recover the rest-pose pelvis reference instead of treating the first
    # video frame as the origin. The requested origin is XZ-only; preserve Y.
    if "pelvis_world" not in data or "trans" not in data:
        raise ValueError("FlowHMR output needs pelvis_world and trans to recover the SMPL-H rest-pose pelvis origin.")
    pelvis_world = np.asarray(data["pelvis_world"], dtype=np.float64)
    saved_trans = np.asarray(data["trans"], dtype=np.float64)
    if pelvis_world.shape != (joints.shape[0], 3) or saved_trans.shape != (joints.shape[0], 3):
        raise ValueError("FlowHMR pelvis_world/trans do not match local_joints_positions.")
    export_y180 = np.diag((-1.0, 1.0, -1.0))
    recovered = pelvis_world - saved_trans @ export_y180
    if not np.isfinite(recovered).all():
        raise ValueError("FlowHMR rest-pose pelvis recovery contains non-finite values.")
    # Convert the recovered rest pelvis into the same post-export basis as the
    # joints, then zero only its X/Z projection. Keep model rest height in Y.
    rest_pelvis = np.median(recovered, axis=0) @ export_y180
    joints[:, :, 0] -= rest_pelvis[0]
    joints[:, :, 2] -= rest_pelvis[2]
    if not np.isfinite(joints).all():
        raise ValueError("FlowHMR joint positions contain non-finite values.")
    return joints


def _project(points_actor: np.ndarray, camera_rt: np.ndarray, intrinsics: np.ndarray,
             scale: float, translation: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    """Project actor points using the fixed actor-to-VGGT yaw convention."""
    world = scale * points_actor + translation[None, None, :]
    camera = np.einsum("tij,tkj->tki", camera_rt[:, :3, :3], world) + camera_rt[:, None, :3, 3]
    depth = camera[:, :, 2]
    safe_depth = np.maximum(depth, 1e-5)
    u = intrinsics[:, None, 0, 0] * camera[:, :, 0] / safe_depth + intrinsics[:, None, 0, 2]
    v = intrinsics[:, None, 1, 1] * camera[:, :, 1] / safe_depth + intrinsics[:, None, 1, 2]
    return np.stack((u, v), axis=-1), depth


_OPENCV_TO_YUP = np.diag((1.0, -1.0, -1.0, 1.0))
_ACTOR_TO_UNITY_WORLD_BASIS = np.diag((-1.0, 1.0, 1.0))
_UNITY_TO_OPENCV_CAMERA_BASIS = np.diag((1.0, -1.0, 1.0))
_DENSE_ALIGNMENT_ITERATIONS = 100
_CAMERA_TRAJECTORY_STEP_FRACTION = 0.10


def transform_camera_track_actor_to_unity(
        actor_positions: np.ndarray, actor_rotations: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    """Convert an actor-space camera pose to Unity world and local-camera bases.

    Actor positions are mirrored on X to match the Unity motion import. Camera
    rotations use separate world and camera-local basis changes: actor world to
    Unity world is an X reflection, while OpenCV camera Y-down to Unity camera
    Y-up is a Y reflection. Applying both reflections around the rotation
    matrix preserves a proper rotation that can be represented by a quaternion.
    """
    positions = np.asarray(actor_positions, dtype=np.float64)
    rotations = np.asarray(actor_rotations, dtype=np.float64)
    if positions.ndim != 2 or positions.shape[1] != 3:
        raise ValueError(f"Camera positions must have shape [frames,3], got {positions.shape}.")
    if rotations.shape != (positions.shape[0], 3, 3):
        raise ValueError(
            f"Camera rotations must have shape [{positions.shape[0]},3,3], got {rotations.shape}.")

    unity_positions = positions @ _ACTOR_TO_UNITY_WORLD_BASIS.T
    unity_rotations = (
        _ACTOR_TO_UNITY_WORLD_BASIS[None]
        @ rotations
        @ _UNITY_TO_OPENCV_CAMERA_BASIS[None]
    )
    if not np.isfinite(unity_positions).all() or not np.isfinite(unity_rotations).all():
        raise ValueError("Camera track contains non-finite values after Unity basis conversion.")
    return unity_positions.astype(np.float32), unity_rotations


def _load_yup_camera_rt(camera_data: Any) -> np.ndarray:
    """Load camera-from-Y-up-world RT from a FlowHMR camera cache.

    ``camera_RT_yup`` is already in the actor/SMPL Y-up basis.  Older or
    lower-level caches expose raw VGGT OpenCV camera-from-world RT instead.
    The latter uses camera Y-down/Z-forward axes, so the same basis change as
    ``runtime_vggt_camera._vggt_opencv_to_yup_rt`` is required before it can
    project the Y-up FlowHMR joints.
    """
    if "camera_RT_yup" in camera_data.files:
        camera_rt = np.asarray(camera_data["camera_RT_yup"], dtype=np.float64)
    elif "RT_vggt" in camera_data.files:
        camera_rt = np.asarray(camera_data["RT_vggt"], dtype=np.float64) @ _OPENCV_TO_YUP
    elif "RT" in camera_data.files or "camera_RT" in camera_data.files:
        key = "RT" if "RT" in camera_data.files else "camera_RT"
        camera_rt = np.asarray(camera_data[key], dtype=np.float64)
        camera_world = str(camera_data["camera_world"]) if "camera_world" in camera_data.files else ""
        if camera_world and "opencv" in camera_world.lower():
            camera_rt = camera_rt @ _OPENCV_TO_YUP
    else:
        raise ValueError("Camera cache has no camera_RT_yup or raw VGGT RT field.")
    if camera_rt.ndim != 3 or camera_rt.shape[1:] != (4, 4) or not np.isfinite(camera_rt).all():
        raise ValueError(f"Camera cache has invalid RT shape or values: {camera_rt.shape}.")
    return camera_rt


def _select_frames(bbox: np.ndarray, image_size_hw: np.ndarray) -> np.ndarray:
    height, width = (float(image_size_hw[0]), float(image_size_hw[1]))
    if bbox.ndim != 2 or bbox.shape[1] != 4:
        raise ValueError(f"FlowHMR bbox must be [frames,4], got {bbox.shape}.")
    widths = bbox[:, 2] - bbox[:, 0]
    heights = bbox[:, 3] - bbox[:, 1]
    finite = np.isfinite(bbox).all(axis=1)
    # A full-frame fallback is not a person observation and cannot calibrate
    # camera distance.  Fail clearly instead of returning a guessed transform.
    valid = (finite & (widths > 2.0) & (heights > 2.0) &
             (widths < width * 0.98) & (heights < height * 0.98) &
             (bbox[:, 0] >= -2.0) & (bbox[:, 1] >= -2.0) &
             (bbox[:, 2] <= width + 2.0) & (bbox[:, 3] <= height + 2.0))
    indices = np.flatnonzero(valid)
    if indices.size < 4:
        raise ValueError("At least four non-full-frame person boxes are required for camera alignment.")
    if indices.size > 64:
        indices = indices[np.linspace(0, indices.size - 1, 64).round().astype(np.int64)]
    return indices


_MHR_TO_SMPLH = (
    (5, 16), (6, 17),       # shoulders
    (7, 18), (8, 19),       # elbows
    (62, 20), (41, 21),     # wrists
    (9, 1), (10, 2),        # hips
    (11, 4), (12, 5),       # knees
    (13, 7), (14, 8),       # ankles
    (15, 10), (18, 11),     # feet/toes
    (69, 12),               # neck
)


def _select_keypoint_observations(keypoints: np.ndarray, actor_joints: np.ndarray,
                                  image_size_hw: np.ndarray) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    if keypoints.ndim != 3 or keypoints.shape[2] != 2 or keypoints.shape[1] < 70:
        raise ValueError(f"Camera keypoints must be [frames,70,2], got {keypoints.shape}.")
    obs = np.stack([keypoints[:, mhr] for mhr, _ in _MHR_TO_SMPLH], axis=1)
    points = np.stack([actor_joints[:, smplh] for _, smplh in _MHR_TO_SMPLH], axis=1)
    height, width = (float(image_size_hw[0]), float(image_size_hw[1]))
    valid = (np.isfinite(obs).all(axis=(1, 2)) &
             (obs[:, :, 0].min(axis=1) >= -2.0) &
             (obs[:, :, 0].max(axis=1) <= width + 2.0) &
             (obs[:, :, 1].min(axis=1) >= -2.0) &
             (obs[:, :, 1].max(axis=1) <= height + 2.0))
    indices = np.flatnonzero(valid)
    if indices.size < 4:
        raise ValueError("At least four valid keypoint frames are required for camera alignment.")
    # Keep every valid frame.  The production camera sidecar is intentionally
    # dense; capping this list to 64 frames makes the camera solve behave like
    # the old sparse global-alignment path and loses the motion signal.
    return points[indices], obs[indices], indices



def _camera_centers_from_rt(camera_rt: np.ndarray) -> np.ndarray:
    """Return camera-to-world centers from world-to-camera matrices."""
    rotation_c2w = camera_rt[:, :3, :3].transpose(0, 2, 1)
    return -np.einsum("nij,nj->ni", rotation_c2w, camera_rt[:, :3, 3])


def _camera_forward_from_rt(camera_rt: np.ndarray) -> np.ndarray:
    """Return normalized camera optical axes in the world basis."""
    rotation_c2w = np.asarray(camera_rt, dtype=np.float64)[:, :3, :3].transpose(0, 2, 1)
    forward = rotation_c2w[:, :, 2]
    return forward / np.maximum(np.linalg.norm(forward, axis=1, keepdims=True), 1e-12)


def _robust_limit(values: np.ndarray, floor: float, mad_scale: float = 8.0) -> float:
    finite = np.asarray(values, dtype=np.float64)
    finite = finite[np.isfinite(finite)]
    if finite.size == 0:
        return float(floor)
    median = float(np.median(finite))
    mad = float(np.median(np.abs(finite - median)))
    return max(float(floor), median + mad_scale * 1.4826 * mad)


def _detect_camera_shot_segments(
        camera_rt: np.ndarray, positions: np.ndarray | None = None) -> np.ndarray:
    """Split persistent camera jumps into shots; leave short terminal flips as outliers."""
    camera_rt = np.asarray(camera_rt, dtype=np.float64)
    frame_count = int(camera_rt.shape[0])
    if frame_count <= 1:
        return np.zeros(frame_count, dtype=np.int64)

    forward = _camera_forward_from_rt(camera_rt)
    forward_dot = np.sum(forward[:-1] * forward[1:], axis=1).clip(-1.0, 1.0)
    rotation_step = np.arccos(forward_dot)
    center_step = np.linalg.norm(np.diff(_camera_centers_from_rt(camera_rt), axis=0), axis=1)
    raw_cut = ((rotation_step > np.deg2rad(55.0)) |
               (center_step > _robust_limit(center_step, 0.75, mad_scale=12.0)))

    candidate_positions = None
    if positions is not None:
        candidate_positions = np.asarray(positions, dtype=np.float64)
        if candidate_positions.shape == (frame_count, 3) and np.isfinite(candidate_positions).all():
            position_step = np.linalg.norm(np.diff(candidate_positions, axis=0), axis=1)
            raw_cut |= position_step > _robust_limit(position_step, 0.75, mad_scale=12.0)
        else:
            candidate_positions = None

    cuts = np.zeros(frame_count, dtype=bool)
    for boundary in np.flatnonzero(raw_cut) + 1:
        post_end = min(frame_count, int(boundary) + 3)
        if post_end - int(boundary) < 3:
            continue
        pre_start = max(0, int(boundary) - 3)
        pre_forward = np.median(forward[pre_start:int(boundary)], axis=0)
        post_forward = np.median(forward[int(boundary):post_end], axis=0)
        pre_forward /= max(float(np.linalg.norm(pre_forward)), 1e-12)
        post_forward /= max(float(np.linalg.norm(post_forward)), 1e-12)
        if float(np.dot(pre_forward, post_forward)) < 0.5:
            cuts[int(boundary)] = True
            continue
        if candidate_positions is not None:
            pre_center = np.median(candidate_positions[pre_start:int(boundary)], axis=0)
            post_center = np.median(candidate_positions[int(boundary):post_end], axis=0)
            if float(np.linalg.norm(post_center - pre_center)) > 0.75:
                cuts[int(boundary)] = True
    return np.cumsum(cuts, dtype=np.int64)


def _smooth_by_camera_segments(values: np.ndarray, segment_ids: np.ndarray,
                               gaussian_filter1d, sigma: float) -> np.ndarray:
    values = np.asarray(values, dtype=np.float64)
    segment_ids = np.asarray(segment_ids, dtype=np.int64).reshape(-1)
    if values.shape[0] != segment_ids.size:
        raise ValueError("Camera segment ids must match the trajectory frame count.")
    result = values.copy()
    for segment in np.unique(segment_ids):
        rows = np.flatnonzero(segment_ids == segment)
        if rows.size >= 2:
            result[rows] = gaussian_filter1d(values[rows], sigma=sigma, axis=0, mode="nearest")
    return result


def _filter_camera_alignment_frames(
        camera_rt: np.ndarray, indices: np.ndarray, points: np.ndarray,
        observations: np.ndarray, segment_ids: np.ndarray) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Remove flipped VGGT samples without deleting persistent shot segments."""
    indices = np.asarray(indices, dtype=np.int64)
    if indices.size <= 4:
        return indices, points, observations
    selected_segments = np.asarray(segment_ids, dtype=np.int64)[indices]
    selected_forward = _camera_forward_from_rt(np.asarray(camera_rt)[indices])
    selected_centers = _camera_centers_from_rt(np.asarray(camera_rt))[indices]
    keep = np.ones(indices.size, dtype=bool)
    for segment in np.unique(selected_segments):
        rows = np.flatnonzero(selected_segments == segment)
        if rows.size == 0:
            continue
        median_forward = np.median(selected_forward[rows], axis=0)
        median_forward /= max(float(np.linalg.norm(median_forward)), 1e-12)
        keep[rows[selected_forward[rows] @ median_forward < 0.5]] = False
        center_dev = np.linalg.norm(
            selected_centers[rows] - np.median(selected_centers[rows], axis=0), axis=1)
        center_limit = _robust_limit(center_dev, 0.35)
        tail_start = max(0, rows.size - max(3, int(np.ceil(rows.size * 0.05))))
        tail_rows = rows[tail_start:]
        terminal_bad = center_dev[tail_start:] > center_limit
        if int(terminal_bad.sum()) > 0 and int(terminal_bad.sum()) <= max(32, int(rows.size * 0.10)):
            keep[tail_rows[terminal_bad]] = False
    if int(keep.sum()) < 4 or bool(keep.all()):
        return indices, points, observations
    return indices[keep], points[keep], observations[keep]


def _interpolate_center_correction(frame_count: int, indices: np.ndarray,
                                   selected_correction: np.ndarray,
                                   segment_ids: np.ndarray | None = None) -> np.ndarray:
    """Interpolate corrections within shots, never across a cut."""
    indices = np.asarray(indices, dtype=np.int64)
    selected_correction = np.asarray(selected_correction, dtype=np.float64)
    if segment_ids is None:
        segment_ids = np.zeros(frame_count, dtype=np.int64)
    segment_ids = np.asarray(segment_ids, dtype=np.int64).reshape(-1)
    if segment_ids.size != frame_count:
        raise ValueError("Camera segment ids must match the trajectory frame count.")
    result = np.zeros((frame_count, selected_correction.shape[1]), dtype=np.float64)
    selected_segments = segment_ids[indices]
    for segment in np.unique(segment_ids):
        full_rows = np.flatnonzero(segment_ids == segment)
        sample_mask = selected_segments == segment
        sample_rows = indices[sample_mask]
        if full_rows.size == 0 or sample_rows.size == 0:
            continue
        order = np.argsort(sample_rows)
        sample_rows = sample_rows[order]
        sample_values = selected_correction[sample_mask][order]
        for axis in range(selected_correction.shape[1]):
            result[full_rows, axis] = np.interp(
                full_rows.astype(np.float64), sample_rows.astype(np.float64), sample_values[:, axis])
    return result


def repair_camera_track_for_shot_cuts(
        camera_rt: np.ndarray, positions: np.ndarray, rotations: np.ndarray
) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Freeze short VGGT outlier runs while preserving shot discontinuities."""
    camera_rt = np.asarray(camera_rt, dtype=np.float64)
    repaired_positions = np.asarray(positions, dtype=np.float64).copy()
    repaired_rotations = np.asarray(rotations, dtype=np.float64).copy()
    if repaired_positions.ndim != 2 or repaired_positions.shape[1] != 3:
        raise ValueError(f"Camera positions must have shape [frames,3], got {repaired_positions.shape}.")
    if repaired_rotations.shape != (len(repaired_positions), 3, 3):
        raise ValueError("Camera rotations must match camera positions.")
    segment_ids = _detect_camera_shot_segments(camera_rt, repaired_positions)

    for segment in np.unique(segment_ids):
        rows = np.flatnonzero(segment_ids == segment)
        if rows.size <= 1:
            continue
        segment_positions = repaired_positions[rows]
        finite = np.isfinite(segment_positions).all(axis=1) & np.isfinite(repaired_rotations[rows]).all(axis=(1, 2))
        position_dev = np.linalg.norm(
            segment_positions - np.median(segment_positions, axis=0), axis=1)
        position_limit = max(0.35, 1.5 * float(np.percentile(position_dev, 95)))
        bad = (~finite) | (position_dev > position_limit)

        forward = repaired_rotations[rows][:, :, 2]
        forward /= np.maximum(np.linalg.norm(forward, axis=1, keepdims=True), 1e-12)
        median_forward = np.median(forward, axis=0)
        median_forward /= max(float(np.linalg.norm(median_forward)), 1e-12)
        bad |= (forward @ median_forward) < 0.5
        rotation_dot = np.sum(forward[:-1] * forward[1:], axis=1)
        bad[1:] |= rotation_dot < 0.5

        position_step = np.linalg.norm(np.diff(segment_positions, axis=0), axis=1)
        bad[1:] |= position_step > _robust_limit(position_step, 0.35)

        deviation_bad = position_dev > position_limit
        terminal_start = max(0, rows.size - max(3, int(np.ceil(rows.size * 0.05))))
        terminal_bad = deviation_bad.copy()
        terminal_bad[:terminal_start] = False
        if int(terminal_bad.sum()) <= max(32, int(rows.size * 0.10)):
            bad |= terminal_bad

        valid = ~bad
        if int(valid.sum()) == 0:
            continue
        valid_rows = rows[valid]
        for local_index, row in enumerate(rows):
            if valid[local_index]:
                continue
            previous = valid_rows[valid_rows < row]
            source = int(previous[-1]) if previous.size else int(valid_rows[0])
            repaired_positions[row] = repaired_positions[source]
            repaired_rotations[row] = repaired_rotations[source]
    return repaired_positions, repaired_rotations, segment_ids


def _smooth_camera_rotations(camera_rt: np.ndarray, gaussian_filter1d, Rotation) -> np.ndarray:
    """Smooth camera-to-world rotations while preserving quaternion signs."""
    rotations = camera_rt[:, :3, :3].transpose(0, 2, 1)
    quaternions = Rotation.from_matrix(rotations).as_quat()
    for index in range(1, len(quaternions)):
        if float(np.dot(quaternions[index - 1], quaternions[index])) < 0.0:
            quaternions[index] *= -1.0
    smoothed = gaussian_filter1d(quaternions, sigma=1.0, axis=0, mode="nearest")
    smoothed /= np.linalg.norm(smoothed, axis=1, keepdims=True).clip(1e-12)
    return Rotation.from_quat(smoothed).as_matrix()


def _make_camera_rt(rotations_c2w: np.ndarray, centers: np.ndarray) -> np.ndarray:
    """Build world-to-camera RT matrices from camera-to-world pose samples."""
    result = np.zeros((len(centers), 4, 4), dtype=np.float64)
    result[:, 3, 3] = 1.0
    result[:, :3, :3] = rotations_c2w.transpose(0, 2, 1)
    result[:, :3, 3] = -np.einsum("nij,nj->ni", result[:, :3, :3], centers)
    return result


def solve_camera_world_alignment(motion_npz_path: str, camera_npz_path: str,
                                 bbox_npz_path: str | None = None,
                                 keypoints_npz_path: str | None = None) -> CameraWorldAlignment:
    """Fit dense actor/camera reprojection and return an actor-to-VGGT transform.

    When image-space keypoints are available, the fit alternates a robust
    actor-origin update with a damped per-frame camera-centre update. Camera
    rotations remain exactly at the VGGT camera rotations; this single-view
    fit is allowed to change translation and camera centres only.
    The keypoint sidecar is expected to be dense; sparse legacy sidecars still
    work, with center corrections interpolated over the camera track.
    """
    try:
        from scipy.optimize import least_squares
        from scipy.ndimage import gaussian_filter1d
        from scipy.spatial.transform import Rotation
    except ImportError as exc:  # pragma: no cover - only hit in an incomplete FlowHMR env
        raise RuntimeError("Camera alignment requires scipy in the FlowHMR environment.") from exc

    with np.load(motion_npz_path, allow_pickle=False) as motion_data:
        actor_joints = _reconstruct_smplh_joints(motion_data)
    with np.load(camera_npz_path, allow_pickle=False) as camera_data:
        camera_rt = _load_yup_camera_rt(camera_data)
        intrinsics = np.asarray(camera_data["K"], dtype=np.float64)
        image_size_hw = np.asarray(camera_data["image_size_hw"], dtype=np.float64).reshape(-1)
    frames = actor_joints.shape[0]
    if camera_rt.shape != (frames, 4, 4) or intrinsics.shape != (frames, 3, 3):
        raise ValueError("Motion and camera artifacts do not have matching frame counts.")
    if image_size_hw.size != 2 or np.any(image_size_hw <= 0):
        raise ValueError("Camera cache has invalid image_size_hw.")
    shot_segments = _detect_camera_shot_segments(camera_rt)
    observation_type = "keypoints"
    if keypoints_npz_path is not None and Path(keypoints_npz_path).is_file():
        with np.load(keypoints_npz_path, allow_pickle=False) as keypoint_data:
            keypoints = np.asarray(keypoint_data["keypoints_2d"], dtype=np.float64)
        if keypoints.shape[0] != frames:
            raise ValueError("Camera keypoint and motion frame counts do not match.")
        points, observations, indices = _select_keypoint_observations(keypoints, actor_joints, image_size_hw)
    else:
        if bbox_npz_path is None:
            raise ValueError("Camera alignment requires a keypoint or bbox cache.")
        with np.load(bbox_npz_path, allow_pickle=False) as bbox_data:
            bbox = np.asarray(bbox_data["bbox"], dtype=np.float64)
        if bbox.shape[0] != frames:
            raise ValueError("Motion, camera, and bbox artifacts do not have matching frame counts.")
        indices = _select_frames(bbox, image_size_hw)
        points = actor_joints[indices]
        observations = bbox[indices]
        observation_type = "bbox"
    indices, points, observations = _filter_camera_alignment_frames(
        camera_rt, indices, points, observations, shot_segments)
    rt = camera_rt[indices]
    k = intrinsics[indices]
    points_fit = points
    observations_fit = observations
    initial_rows = np.arange(len(indices), dtype=np.int64)
    # Keep the initial global search bounded. The subsequent origin and
    # trajectory iterations below use every valid dense frame.
    if observation_type == "keypoints" and len(initial_rows) > 64:
        initial_rows = np.linspace(0, len(initial_rows) - 1, 64).round().astype(np.int64)
    rt_initial = rt[initial_rows]
    k_initial = k[initial_rows]
    points_initial = points_fit[initial_rows]
    observations_initial = observations_fit[initial_rows]
    if observation_type == "keypoints":
        observed_height = float(np.median(observations_initial[:, :, 1].max(axis=1) - observations_initial[:, :, 1].min(axis=1)))
    else:
        observed_height = float(np.median(observations_initial[:, 3] - observations_initial[:, 1]))
    body_height = float(np.median(np.max(points_initial[:, :, 1], axis=1) - np.min(points_initial[:, :, 1], axis=1)))
    if not np.isfinite(body_height) or body_height <= 1e-4:
        raise ValueError("FlowHMR body height is invalid for camera alignment.")
    fy = float(np.median(k_initial[:, 1, 1]))
    initial_depth = max(0.2, fy * body_height / max(observed_height, 1.0))
    if observation_type == "keypoints":
        first_center = observations_initial.mean(axis=1)
    else:
        first_center = (observations_initial[:, :2] + observations_initial[:, 2:]) * 0.5
    image_center = np.stack((k_initial[:, 0, 2], k_initial[:, 1, 2]), axis=-1)
    ray_offsets = (first_center - image_center) / np.stack((k_initial[:, 0, 0], k_initial[:, 1, 1]), axis=-1)
    actor_center = np.median(points_initial.mean(axis=1), axis=0)

    # The ray is measured in camera coordinates.  Convert it through the
    # selected frame's camera-to-world pose before using it as the initial
    # actor-to-world translation.  With the Y-up cache this is essential: the
    # camera's forward axis is -world Z, so putting ``initial_depth`` directly
    # on world Z places the person behind the camera.
    camera_targets = np.column_stack((ray_offsets * initial_depth,
                                      np.full(len(ray_offsets), initial_depth),
                                      np.ones(len(ray_offsets))))
    camera_to_world = np.linalg.inv(rt_initial)
    world_targets = np.einsum("tij,tj->ti", camera_to_world, camera_targets)
    target_center_world = np.median(world_targets[:, :3], axis=0)

    def residual(translation: np.ndarray) -> np.ndarray:
        # FlowHMR's SMPL-H joint positions are in model meters.  Keeping their
        # scale fixed anchors the monocular camera distance to a real unit.
        projected, depth = _project(points_initial, rt_initial, k_initial, 1.0, translation)
        if observation_type == "keypoints":
            center_residual = ((projected - observations_initial) /
                               np.asarray((image_size_hw[1], image_size_hw[0])))
            behind = np.minimum(depth, 0.0)
            depth_residual = (np.abs(behind).mean(axis=1) / max(initial_depth, 1e-3))[:, None]
            return np.concatenate((center_residual.reshape(-1), np.repeat(depth_residual, projected.shape[1], axis=1).reshape(-1)))
        predicted = np.stack((projected[:, :, 0].min(axis=1), projected[:, :, 1].min(axis=1),
                              projected[:, :, 0].max(axis=1), projected[:, :, 1].max(axis=1)), axis=1)
        obs_center = (observations_initial[:, :2] + observations_initial[:, 2:]) * 0.5
        pred_center = (predicted[:, :2] + predicted[:, 2:]) * 0.5
        obs_size = np.maximum(observations_initial[:, 2:] - observations_initial[:, :2], 2.0)
        pred_size = np.maximum(predicted[:, 2:] - predicted[:, :2], 2.0)
        center_residual = (pred_center - obs_center) / np.asarray((image_size_hw[1], image_size_hw[0]))
        size_residual = np.log(pred_size / obs_size)
        behind = np.minimum(depth, 0.0)
        depth_residual = (np.abs(behind).mean(axis=1) / max(initial_depth, 1e-3))[:, None]
        return np.concatenate((center_residual, size_residual, depth_residual), axis=1).reshape(-1)

    bounds = (np.asarray((-100.0, -100.0, -100.0)),
              np.asarray((100.0, 100.0, 100.0)))
    translation0 = target_center_world - actor_center
    fitted = least_squares(
        residual, translation0, bounds=bounds, loss="soft_l1", f_scale=0.02, max_nfev=2000,
    )
    candidates = [translation0]
    if np.isfinite(fitted.x).all():
        candidates.append(fitted.x)

    def candidate_error(parameters: np.ndarray) -> tuple[float, np.ndarray, np.ndarray]:
        projected, depth = _project(points_initial, rt_initial, k_initial, 1.0, parameters)
        if observation_type == "keypoints":
            error_values = np.linalg.norm(projected - observations_initial, axis=2).reshape(-1)
        else:
            predicted = np.stack((projected[:, :, 0].min(axis=1), projected[:, :, 1].min(axis=1),
                                  projected[:, :, 0].max(axis=1), projected[:, :, 1].max(axis=1)), axis=1)
            error_values = np.linalg.norm(((predicted[:, :2] + predicted[:, 2:]) -
                                           (observations_initial[:, :2] + observations_initial[:, 2:])) * 0.5, axis=1)
        score = float(np.median(error_values)) if np.isfinite(error_values).all() else float("inf")
        if np.any(depth <= 0.0):
            score = float("inf")
        return score, projected, depth

    result_x = min(candidates, key=lambda candidate: candidate_error(candidate)[0])
    best_score, projected, depth = candidate_error(result_x)
    if not np.isfinite(result_x).all() or not np.isfinite(best_score):
        raise ValueError("Camera alignment did not converge to a finite positive-depth solution.")
    scale = 1.0
    translation = result_x.astype(np.float64)
    if best_score > max(image_size_hw) * 0.15:
        raise ValueError(f"Camera alignment residual is too large: median_observation_error_px={best_score:.2f}")

    if observation_type != "keypoints":
        return CameraWorldAlignment(scale, translation, best_score, int(indices.size), observation_type)

    # Origin first, then camera trajectory. This repeats the approved 100-step
    # alternating schedule; the actor remains metric and only translation is
    # re-fit globally, while each camera centre takes a damped 10% update.
    # Keep the VGGT camera-to-world rotations byte-for-byte equivalent to the
    # loaded camera cache. No per-frame rotation smoothing or optimization is
    # applied in this path.
    rotations_full = camera_rt[:, :3, :3].transpose(0, 2, 1).copy()
    original_centers_full = _smooth_by_camera_segments(
        _camera_centers_from_rt(camera_rt), shot_segments, gaussian_filter1d, sigma=1.0)
    rotations = rotations_full[indices]
    reference_centers = original_centers_full[indices].copy()
    centers = reference_centers.copy()
    iteration_points = points
    iteration_observations = observations
    iteration_k = k

    def make_selected_rt(selected_centers: np.ndarray) -> np.ndarray:
        return _make_camera_rt(rotations, selected_centers)

    def reprojection_errors(selected_centers: np.ndarray, selected_translation: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
        projected_points, point_depths = _project(
            iteration_points, make_selected_rt(selected_centers), iteration_k,
            scale, selected_translation)
        return np.linalg.norm(projected_points - iteration_observations, axis=2), point_depths

    def objective(selected_centers: np.ndarray, selected_translation: np.ndarray) -> float:
        errors, point_depths = reprojection_errors(selected_centers, selected_translation)
        if not np.isfinite(errors).all() or np.any(point_depths <= 0.0):
            return float("inf")
        return float(np.mean(errors))

    for _ in range(_DENSE_ALIGNMENT_ITERATIONS):
        current_rt = make_selected_rt(centers)
        current_objective = objective(centers, translation)

        def translation_residual(candidate_translation: np.ndarray) -> np.ndarray:
            projected_points, _ = _project(
                iteration_points, current_rt, iteration_k, scale, candidate_translation)
            return (projected_points - iteration_observations).reshape(-1)

        origin_fit = least_squares(
            translation_residual,
            translation,
            loss="soft_l1",
            f_scale=20.0,
            x_scale="jac",
            max_nfev=40,
        )
        origin_delta = np.asarray(origin_fit.x, dtype=np.float64) - translation
        origin_factor = 1.0
        while origin_factor >= 1.0 / 128.0:
            candidate_translation = translation + origin_factor * origin_delta
            candidate_objective = objective(centers, candidate_translation)
            if candidate_objective <= current_objective:
                translation = candidate_translation
                current_objective = candidate_objective
                break
            origin_factor *= 0.5

        world_points = scale * iteration_points + translation[None, None, :]
        rotation_vggt_to_camera = rotations.transpose(0, 2, 1)
        center_delta = np.zeros_like(centers)
        for frame in range(len(indices)):
            camera_points = (world_points[frame] - centers[frame][None, :]) @ rotation_vggt_to_camera[frame].T
            z = camera_points[:, 2]
            valid = np.isfinite(iteration_observations[frame]).all(axis=1) & (z > 1e-4)
            if int(valid.sum()) < 6:
                continue
            xyz = camera_points[valid]
            fx, fy = float(iteration_k[frame, 0, 0]), float(iteration_k[frame, 1, 1])
            cx, cy = float(iteration_k[frame, 0, 2]), float(iteration_k[frame, 1, 2])
            predicted = np.column_stack((fx * xyz[:, 0] / xyz[:, 2] + cx,
                                         fy * xyz[:, 1] / xyz[:, 2] + cy))
            residual = iteration_observations[frame, valid] - predicted
            errors = np.linalg.norm(residual, axis=1)
            weights = 1.0 / np.sqrt(1.0 + (errors / 20.0) ** 2)
            camera_rotation = rotation_vggt_to_camera[frame]
            row_x, row_y, row_z = camera_rotation[0], camera_rotation[1], camera_rotation[2]
            xx, yy, zz = xyz[:, 0], xyz[:, 1], xyz[:, 2]
            du = fx * (-row_x[None, :] * zz[:, None] + xx[:, None] * row_z[None, :]) / (zz[:, None] ** 2)
            dv = fy * (-row_y[None, :] * zz[:, None] + yy[:, None] * row_z[None, :]) / (zz[:, None] ** 2)
            jacobian = np.empty((2 * len(xyz), 3), dtype=np.float64)
            jacobian[0::2], jacobian[1::2] = du, dv
            rhs = residual.reshape(-1)
            row_weights = np.repeat(weights, 2)
            jacobian *= row_weights[:, None]
            rhs *= row_weights
            # A weak VGGT prior keeps per-frame center updates identifiable.
            prior_weight = 0.03
            augmented_jacobian = np.vstack((jacobian, np.sqrt(prior_weight) * np.eye(3)))
            augmented_rhs = np.r_[rhs, np.sqrt(prior_weight) * (reference_centers[frame] - centers[frame])]
            step, *_ = np.linalg.lstsq(augmented_jacobian, augmented_rhs, rcond=None)
            step_norm = float(np.linalg.norm(step))
            if step_norm > 0.25:
                step *= 0.25 / step_norm
            center_delta[frame] = step
        center_delta = _smooth_by_camera_segments(
            center_delta, shot_segments[indices], gaussian_filter1d, sigma=2.0)
        trajectory_factor = 1.0
        while trajectory_factor >= 1.0 / 128.0:
            candidate_centers = centers + _CAMERA_TRAJECTORY_STEP_FRACTION * trajectory_factor * center_delta
            candidate_objective = objective(candidate_centers, translation)
            if candidate_objective <= current_objective:
                centers = candidate_centers
                break
            trajectory_factor *= 0.5

    fitted_errors, fitted_depths = reprojection_errors(centers, translation)
    finite_errors = fitted_errors[np.isfinite(fitted_errors)]
    if finite_errors.size == 0 or np.any(fitted_depths <= 0.0):
        raise ValueError("Dense camera trajectory fit did not converge to finite positive-depth projections.")
    full_correction = _interpolate_center_correction(
        len(camera_rt), indices, centers - reference_centers, shot_segments)
    fitted_centers_full = original_centers_full + full_correction
    median_error = float(np.median(finite_errors))
    if median_error > max(image_size_hw) * 0.15:
        raise ValueError(f"Dense camera trajectory residual is too large: median_observation_error_px={median_error:.2f}")
    return CameraWorldAlignment(
        scale,
        translation.astype(np.float64),
        median_error,
        int(len(indices)),
        observation_type,
        fitted_centers_full.astype(np.float64),
        rotations_full.astype(np.float64),
        _DENSE_ALIGNMENT_ITERATIONS,
        _CAMERA_TRAJECTORY_STEP_FRACTION,
        int(len(indices)),
        "vggt_raw",
    )


def transform_camera_track_to_actor_world(camera_npz_path: str, alignment: CameraWorldAlignment) -> tuple[np.ndarray, np.ndarray]:
    """Return actor-world camera positions and camera-to-world rotations."""
    inverse_alignment = alignment.vggt_to_actor
    if alignment.camera_positions_vggt is not None and alignment.camera_rotations_vggt is not None:
        if alignment.camera_positions_vggt.ndim != 2 or alignment.camera_positions_vggt.shape[1] != 3:
            raise ValueError("Fitted VGGT camera positions must have shape [frames,3].")
        if alignment.camera_rotations_vggt.shape != (len(alignment.camera_positions_vggt), 3, 3):
            raise ValueError("Fitted VGGT camera rotations do not match the camera position track.")
        camera_actor_positions = (
            alignment.camera_positions_vggt @ inverse_alignment[:3, :3].T
            + inverse_alignment[:3, 3][None, :]
        )
        rotations_vggt_to_actor = inverse_alignment[:3, :3] * float(alignment.scale)
        rotations_actor = rotations_vggt_to_actor[None] @ alignment.camera_rotations_vggt
        if not np.isfinite(camera_actor_positions).all() or not np.isfinite(rotations_actor).all():
            raise ValueError("Fitted camera track contains non-finite values after actor-space alignment.")
        return camera_actor_positions.astype(np.float32), rotations_actor.astype(np.float64)

    with np.load(camera_npz_path, allow_pickle=False) as data:
        camera_rt = _load_yup_camera_rt(data)
    camera_world = np.linalg.inv(camera_rt)
    camera_actor = inverse_alignment[None] @ camera_world
    # The inverse similarity's linear block is R^T / scale. Camera rotations
    # need only R^T; retaining or dividing scale here yields a non-orthogonal
    # matrix and changes the resulting orientation.
    rotation_vggt_to_actor = inverse_alignment[:3, :3] * float(alignment.scale)
    rotations = rotation_vggt_to_actor[None] @ camera_world[:, :3, :3]
    if not np.isfinite(camera_actor).all() or not np.isfinite(rotations).all():
        raise ValueError("Camera transform contains non-finite values after alignment.")
    return camera_actor[:, :3, 3].astype(np.float32), rotations.astype(np.float64)
