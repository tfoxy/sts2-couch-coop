extends Control

const ControlClient = preload("res://packs/couch-seat/control_client.gd")
const SeatSettings = preload("res://packs/couch-seat/seatSettings.json")
const STREAM_PROTOCOL = 24
const INPUT_RESULT_SECONDS = 4.0

var control: Node
var _api: RefCounted
var _view: Node
var _descriptor: Dictionary = {}
var _overlay: CanvasLayer
var _status: Label
var _last_input: Label
var _input_hide_timer: Timer
var _report_path := ""


func _shell_init(api: RefCounted) -> void:
	_api = api
	_api.log("Couch seat initialized")


func _ready() -> void:
	set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	mouse_filter = Control.MOUSE_FILTER_IGNORE
	# Stay above the stream's canvases while sharing its content coordinate system.
	_overlay = CanvasLayer.new()
	_overlay.layer = 1024
	add_child(_overlay)
	# The overlay sits over the game's top-left HUD, so it only appears when something needs attention:
	# a connection state other than Connected, or an input the host did not accept.
	_status = _overlay_label(Vector2(8, 8))
	_last_input = _overlay_label(Vector2(8, 40))
	_input_hide_timer = Timer.new()
	_input_hide_timer.one_shot = true
	_input_hide_timer.wait_time = INPUT_RESULT_SECONDS
	_input_hide_timer.timeout.connect(_last_input.hide)
	add_child(_input_hide_timer)
	control = ControlClient.new()
	control.origin = _api.host_origin
	control.player_name = _api.player_name
	control.diagnostics = _api.config("COUCH_PACK_DIAGNOSTICS") == "1"
	control.aspect = size.x / size.y if size.y > 0 else 16.0 / 9.0
	var settings := {}
	for definition: Dictionary in SeatSettings.data:
		settings[definition["key"]] = _api.settings.get(definition["key"], definition["default"])
	control.refresh_rate = int(settings["refresh_rate"])
	control.stretch_enabled = settings["stretch"]
	control.status_changed.connect(_show_status)
	control.input_result.connect(_show_input_result)
	control.failed.connect(_control_failed)
	control.descriptor_received.connect(_connect_descriptor)
	add_child(control)
	control.start()


func _receiver_options() -> Dictionary:
	var cache: String = _api.data_dir("cache")
	var state: String = _api.data_dir("state")
	if cache.is_empty() or state.is_empty():
		return {}
	_report_path = state.path_join("applied.json")
	# A report left by an earlier session must not explain how this one ends.
	if FileAccess.file_exists(_report_path):
		DirAccess.remove_absolute(_report_path)
	var options := {"RS_RECEIVER_OUT": _report_path,
		"RS_RECEIVER_CACHE_DIR": cache,
		"RS_RECEIVER_CACHE_MODE": "warm", "RS_RECEIVER_LOG": "summary",
		"RS_RECEIVER_RECEIVED_MAX_BYTES": "0", "RS_RECEIVER_MEMORY_BUDGET_BYTES": "134217728"}
	# The API creates the default cache directory. Warm mode also needs an override to exist.
	var cache_override: String = _api.config("RS_RECEIVER_CACHE_DIR")
	if not cache_override.is_empty() and _api.config("RS_RECEIVER_CACHE_MODE", "warm") == "warm":
		DirAccess.make_dir_recursive_absolute(cache_override)
	return options


func _connect_descriptor(descriptor: Dictionary) -> void:
	if descriptor == _descriptor:
		return
	_descriptor = descriptor.duplicate(true)
	if _view != null:
		remove_child(_view)
		_view.queue_free()
		_view = null
	var protocol: Variant = descriptor.get("protocol")
	if not (protocol is int or protocol is float) or protocol != STREAM_PROTOCOL:
		_show_status("Unsupported stream protocol (expected render-stream/%d)" % STREAM_PROTOCOL)
		_api.log(_status.text)
		return
	var options := _receiver_options()
	if not options.is_empty():
		_view = _api.create_render_stream_view(options)
	if _view == null:
		_show_status("Stream view unavailable")
		return
	_view.fit_presentation = true
	var client: RefCounted = _view.live_client()
	client.origin = control.origin
	client.tapped.connect(_tapped)
	_view.first_frame.connect(_receiver_first_frame)
	_view.finished.connect(_receiver_finished)
	# Older receivers reject unknown descriptor keys.
	if descriptor.has("inputEcho") and not client.has_method("take_tap_echo"):
		descriptor = descriptor.duplicate()
		descriptor.erase("inputEcho")
	var result: Error = client.connect_descriptor(descriptor)
	if result != OK:
		_show_status("Stream descriptor refused")
		_view.free()
		_view = null
		return
	add_child(_view)


func _tapped(screen_pos: Vector2, item: int, game_pos: Vector2) -> void:
	var client: RefCounted = _view.live_client()
	var echo: Variant = client.take_tap_echo() if client.has_method("take_tap_echo") else null
	control.tapped(screen_pos, item, game_pos, echo)


func _receiver_first_frame() -> void:
	# CanvasLayer ignores the global canvas transform that the receiver adopts for host content.
	_overlay.transform = get_viewport().global_canvas_transform
	control.first_frame()


func _receiver_finished(code: int) -> void:
	if code == 0:
		_api.log("Stream finished (code 0)")
		_api.leave("The host ended the stream")
		return
	var failure: Dictionary = _report_failure()
	var detail := ""
	if not failure.is_empty():
		detail = ": %s %s" % [failure.get("reason", ""), failure.get("detail", "")]
	_api.log(("Stream ended with an error (code %d)" % code) + detail.strip_edges(false, true))
	if failure.get("reason", "") == "live-disconnected":
		_api.leave("Lost the connection to the host")
	else:
		_api.leave("The stream stopped unexpectedly")


func _control_failed(text: String) -> void:
	# A failed seat cannot recover on its own, so return to the hosts screen with the reason.
	_api.log("Connection failed: " + text)
	var reason := text
	match text:
		"Seat disconnected", "Control disconnected":
			reason = "Lost the connection to the host"
		"Control connection failed", "Seat connection failed":
			reason = "Could not connect to the host"
		"Join rejected":
			reason = "The host did not let you join"
	# Deferred: a failure can happen while the shell is still adding this entry.
	_api.leave.call_deferred(reason)


func _report_failure() -> Dictionary:
	if _report_path.is_empty() or not FileAccess.file_exists(_report_path):
		return {}
	var report: Variant = JSON.parse_string(FileAccess.get_file_as_string(_report_path))
	if report is Dictionary and report.get("failure") is Dictionary:
		return report["failure"]
	return {}


func _overlay_label(at: Vector2) -> Label:
	var label := Label.new()
	label.mouse_filter = Control.MOUSE_FILTER_IGNORE
	label.position = at
	var background := StyleBoxFlat.new()
	background.bg_color = Color(0, 0, 0, 0.7)
	background.set_corner_radius_all(4)
	background.set_content_margin_all(6)
	label.add_theme_stylebox_override("normal", background)
	label.hide()
	_overlay.add_child(label)
	return label


func _show_status(text: String) -> void:
	_status.text = text
	_status.visible = text != "Connected"


func _show_input_result(text: String) -> void:
	_last_input.text = "Input: " + text
	_last_input.visible = text != "ok"
	if _last_input.visible:
		_input_hide_timer.start()
