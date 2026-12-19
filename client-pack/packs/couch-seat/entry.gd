extends Control

const ControlClient = preload("res://packs/couch-seat/control_client.gd")
const SeatSettings = preload("res://packs/couch-seat/seatSettings.json")
const STREAM_PROTOCOL = 24

var control: Node
var _api: RefCounted
var _view: Node
var _descriptor: Dictionary = {}
var _overlay: CanvasLayer
var _status: Label
var _last_input: Label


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
	_status = Label.new()
	_status.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_status.position = Vector2(8, 8)
	_overlay.add_child(_status)
	_last_input = Label.new()
	_last_input.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_last_input.position = Vector2(8, 30)
	_overlay.add_child(_last_input)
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
	control.status_changed.connect(func(text: String) -> void: _status.text = text)
	control.input_result.connect(func(text: String) -> void: _last_input.text = "Input: " + text)
	control.descriptor_received.connect(_connect_descriptor)
	add_child(control)
	control.start()


func _receiver_options() -> Dictionary:
	var cache: String = _api.data_dir("cache")
	var state: String = _api.data_dir("state")
	if cache.is_empty() or state.is_empty():
		return {}
	var options := {"RS_RECEIVER_OUT": state.path_join("applied.json"),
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
		_status.text = "Unsupported stream protocol (expected render-stream/%d)" % STREAM_PROTOCOL
		_api.log(_status.text)
		return
	var options := _receiver_options()
	if not options.is_empty():
		_view = _api.create_render_stream_view(options)
	if _view == null:
		_status.text = "Stream view unavailable"
		return
	_view.fit_presentation = true
	var client: RefCounted = _view.live_client()
	client.origin = control.origin
	client.tapped.connect(control.tapped)
	_view.first_frame.connect(_receiver_first_frame)
	_view.finished.connect(_receiver_finished)
	var result: Error = client.connect_descriptor(descriptor)
	if result != OK:
		_status.text = "Stream descriptor refused"
		_view.free()
		_view = null
		return
	add_child(_view)


func _receiver_first_frame() -> void:
	# CanvasLayer ignores the global canvas transform that the receiver adopts for host content.
	_overlay.transform = get_viewport().global_canvas_transform
	control.first_frame()


func _receiver_finished(code: int) -> void:
	var reason := "Stream finished (code 0)"
	if code != 0:
		reason = "Stream ended with an error (code %d)" % code
		_api.log(reason)
	_api.leave(reason)
