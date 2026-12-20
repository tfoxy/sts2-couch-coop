extends SceneTree
## Exercise the packaged entry against a signal-driven stand-in for the shell API.

const Entry = preload("res://packs/couch-seat/entry.tscn")


class FakeLive extends RefCounted:
	signal tapped(screen_pos: Vector2, item: int, game_pos: Vector2)
	var origin := ""
	var descriptor: Dictionary

	func connect_descriptor(value: Dictionary) -> Error:
		assert(value["protocol"] == 24)
		assert(value["url"] == "/render-stream")
		assert(value["resourceBase"] == "/resources")
		assert(value["presentation"] == [1920.0, 1080.0])
		if self is EchoLive:
			assert(value["inputEcho"] == true)
		else:
			assert(not value.has("inputEcho"))
		descriptor = value
		return OK


class EchoLive extends FakeLive:
	var pending: Variant

	func take_tap_echo() -> Variant:
		var tag: Variant = pending
		pending = null
		return tag


class FakeView extends Node:
	signal first_frame
	signal finished(code: int)
	var client := FakeLive.new()
	var fit_presentation := false

	func _ready() -> void:
		assert(fit_presentation)
		assert(get_viewport() == get_window())
		# Simulate the receiver adopting a host canvas with three presentation pixels per unit.
		get_window().content_scale_size = Vector2i(1920, 1080)
		get_window().global_canvas_transform = Transform2D(Vector2(3, 0), Vector2(0, 3), Vector2.ZERO)

	func live_client() -> RefCounted:
		return client

	func debug_state_json() -> String:
		return ""


class FakeApi extends RefCounted:
	var core_api := 1
	var shell_version := "offline"
	var host_origin := "http://127.0.0.1:13337"
	var player_name := "Native client"
	var settings: Dictionary = {}
	var data_dir_calls: Array[String] = []
	var view_options: Array[Dictionary] = []
	var leave_reasons: Array[String] = []
	var log_lines: Array[String] = []
	var _tree: SceneTree
	var _overrides: Dictionary = {}

	func _init(tree: SceneTree) -> void:
		_tree = tree
		for arg: String in OS.get_cmdline_user_args():
			if arg.begins_with("--host-origin="):
				host_origin = arg.trim_prefix("--host-origin=")
			elif arg.begins_with("--player-name="):
				player_name = arg.trim_prefix("--player-name=")
			elif arg.begins_with("--seat-settings="):
				settings = JSON.parse_string(arg.trim_prefix("--seat-settings="))
			elif arg.begins_with("--rs-env="):
				var pair := arg.trim_prefix("--rs-env=").split("=", true, 1)
				if pair.size() == 2:
					_overrides[pair[0]] = pair[1]

	func config(key: String, fallback: String = "") -> String:
		var value := OS.get_environment(key)
		if value.is_empty():
			value = _overrides.get(key, "")
		return fallback if value.is_empty() else value

	func safe_area() -> Rect2i:
		return Rect2i(Vector2i.ZERO, _tree.root.size)

	func set_keep_screen_on(_on: bool) -> void:
		pass

	func leave(reason: String) -> void:
		leave_reasons.append(reason)
		self.log("leaving: " + reason)
		_tree.quit()

	func log(text: String) -> void:
		log_lines.append(text)
		print("[pack] " + text)

	func data_dir(name: String) -> String:
		data_dir_calls.append(name)
		assert(name in ["cache", "state"])
		var path := ProjectSettings.globalize_path("user://pack-data/couch-seat/" + name)
		assert(DirAccess.make_dir_recursive_absolute(path) == OK)
		return path

	func create_render_stream_view(options: Dictionary) -> Node:
		view_options.append(options.duplicate())
		var effective := {}
		for key: String in options:
			assert(key.begins_with("RS_RECEIVER_") and options[key] is String)
			effective[key] = config(key, options[key])
		if effective["RS_RECEIVER_CACHE_MODE"] == "warm":
			assert(DirAccess.dir_exists_absolute(effective["RS_RECEIVER_CACHE_DIR"]))
		print("[offline] receiver-config: " + JSON.stringify(effective))
		var view := FakeView.new()
		if "--input-echo" in OS.get_cmdline_user_args():
			view.client = EchoLive.new()
		return view


var _api: FakeApi
var _entry: Control
var _input_results: Array[String] = []


func _initialize() -> void:
	root.size = Vector2i(1280, 800)
	root.content_scale_size = Vector2i(1280, 800)
	root.content_scale_mode = Window.CONTENT_SCALE_MODE_CANVAS_ITEMS
	_start.call_deferred()
	create_timer(15).timeout.connect(func() -> void:
		push_error("Offline control test timed out")
		quit(1))


func _start() -> void:
	_api = FakeApi.new(self)
	_entry = Entry.instantiate()
	_entry._shell_init(_api)
	root.add_child(_entry)
	_entry.control.presentation_changed.connect(_presentation)
	_entry.control.input_result.connect(func(text: String) -> void:
		assert(_entry._last_input.text == "Input: " + text)
		# Accepted input stays quiet over the HUD; a refusal is shown.
		assert(_entry._last_input.visible == (text != "ok"))
		assert(not _entry._status.visible)
		_input_results.append(text)
		print("[offline] input-result: " + text)
		if _input_results.size() == 1:
			assert(text == "ok")
		else:
			assert(_input_results == ["ok", "access-denied"])
			_finish())
	_entry.control.status_changed.connect(func(text: String) -> void:
		if text == "Join rejected" or text == "Invalid seat route":
			print("[offline] " + text)
			quit())


func _finish() -> void:
	var args := OS.get_cmdline_user_args()
	if "--receiver-disconnect" in args:
		var report := FileAccess.open(_entry._report_path, FileAccess.WRITE)
		report.store_string(JSON.stringify({"status": "replay-failure", "failure": {"seq": 9,
			"reason": "live-disconnected", "detail": "the connection closed"}}))
		report.close()
		_entry._view.finished.emit(3)
		assert(_api.leave_reasons == ["Lost the connection to the host"])
		assert(_api.log_lines.slice(-2) == ["Stream ended with an error (code 3): live-disconnected the connection closed",
			"leaving: Lost the connection to the host"])
		return
	if "--receiver-error" not in args:
		_entry._view.finished.emit(0)
		assert(_api.leave_reasons == ["The host ended the stream"])
		return
	_entry._view.finished.emit(2)
	assert(_api.leave_reasons == ["The stream stopped unexpectedly"])
	assert(_api.log_lines.slice(-2) == ["Stream ended with an error (code 2)",
		"leaving: The stream stopped unexpectedly"])


func _presentation(epoch: int, _ready: bool) -> void:
	if epoch >= 0 and "--unsupported-stream-protocol" in OS.get_cmdline_user_args():
		assert(_entry._view == null)
		assert(_api.view_options.is_empty())
		assert(_entry._status.text == "Unsupported stream protocol (expected render-stream/24)")
		quit()
		return
	var view: FakeView = _entry._view
	if view == null:
		return
	assert(view.client.origin == _api.host_origin)
	assert(_api.data_dir_calls == ["cache", "state"])
	assert(_api.view_options == [{
		"RS_RECEIVER_OUT": ProjectSettings.globalize_path("user://pack-data/couch-seat/state/applied.json"),
		"RS_RECEIVER_CACHE_DIR": ProjectSettings.globalize_path("user://pack-data/couch-seat/cache"),
		"RS_RECEIVER_CACHE_MODE": "warm",
		"RS_RECEIVER_LOG": "summary",
		"RS_RECEIVER_RECEIVED_MAX_BYTES": "0",
		"RS_RECEIVER_MEMORY_BUDGET_BYTES": "134217728",
	}])
	assert(view.get_parent() == _entry)
	assert(root.find_children("*", "SubViewport", true, false).is_empty())
	assert(root.find_children("*", "SubViewportContainer", true, false).is_empty())
	# Before the fake receiver's first frame, there must be no presentation receipt.
	view.first_frame.emit()
	view.first_frame.emit()
	for label: Label in [_entry._status, _entry._last_input]:
		assert(label.get_canvas_transform() == root.global_canvas_transform)
		assert(label.mouse_filter == Control.MOUSE_FILTER_IGNORE)
	print("[offline] direct-window receiver and content-space overlay")
	if view.client is EchoLive and epoch == 42:
		view.client.pending = {"stream_id": "0123456789abcdef0123456789abcdef", "run": 3, "seq": 7}
	view.client.tapped.emit(Vector2(100, 200), 99, Vector2(812, 640))
