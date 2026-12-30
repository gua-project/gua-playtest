extends Control

const Adapter := preload("res://addons/gua/gua_auto_adapter.gd")
const TICK_US := 20000
var ui := Adapter.new()
var paired := false
var elapsed := 0.0
var dash_remaining := 0


func _ready() -> void:
	var player_port := OS.get_environment("GUA_BRIDGE_PORT").to_int()
	var control_port := OS.get_environment("GUA_PLAYTEST_CONTROL_PORT")
	var key := OS.get_environment("GUA_PLAYTEST_CONTROL_KEY")
	OS.unset_environment("GUA_PLAYTEST_CONTROL_PORT")
	OS.unset_environment("GUA_PLAYTEST_CONTROL_KEY")
	if OS.get_environment("GUA_OBSERVATION_PROFILE") != "player" or player_port <= 0:
		_fail()
		return
	ui.attach(self)
	var flavor := FileAccess.get_file_as_string("res://host-flavor.txt").strip_edges()
	var info := ui.get_build_info()
	if flavor not in ["development", "qa"] or info.get("flavor") != flavor or not info.get("remoteEnabled", false) \
			or (flavor == "qa" and info.get("configuration") != "Release"):
		push_error("Gua build mismatch. Use the intended development or QA binary from the same source as the adapter.")
		_fail()
		return
	ui.game_input_action_changed.connect(_on_input)
	if not ui.configure_game_input_actions("course", [
			{"id": "dash", "description": "Dash ten steps", "value_type": "button"},
			{"id": "right", "description": "Move right", "value_type": "button", "holdable": true},
			{"id": "debug_reset", "description": "Private course reset", "agent_exposure": "private"},
	], true):
		_fail()
		return
	ui.update("course")
	paired = not control_port.is_empty() or not key.is_empty()
	if paired:
		if not control_port.is_valid_int() or not ui.start_local_playtest(player_port, control_port.to_int(),
				key, _simulate, TICK_US, Adapter.GameTimeScope.LOGIC, Adapter.GameTimeControl.ALL):
			_fail()
	elif not ui.start_inspector_bridge(player_port):
		_fail()


func _fail() -> void:
	push_error("Local Player launch failed. Check both listeners and the Gua development or QA addon.")
	set_process(false)
	get_tree().quit(2)


func _on_input(id: String, value: Variant) -> void:
	if id == "dash" and value:
		dash_remaining = 10


func _simulate(_tick: int, delta: float) -> bool:
	if dash_remaining > 0 or ui.get_game_input_action_value("right", false):
		$actor.position.x += 50.0 * delta
		dash_remaining = maxi(0, dash_remaining - 1)
		$position_label.text = "Position %d" % roundi($actor.position.x)
		queue_redraw()
	return true


func _draw() -> void:
	draw_line(Vector2(50, 160), Vector2(550, 160), Color("64748b"), 3)
	for step in 11:
		draw_circle(Vector2(50 + step * 50, 160), 5, Color("cbd5e1"))
	draw_circle(Vector2(50 + $actor.position.x * 50, 160), 15, Color("2dd4bf"))


func _process(delta: float) -> void:
	if not paired:
		elapsed += delta
		while elapsed >= TICK_US / 1000000.0:
			elapsed -= TICK_US / 1000000.0
			_simulate(0, TICK_US / 1000000.0)
	# Pump observation, input and cleanup even when the simulation is paused.
	ui.update("course")


func _exit_tree() -> void:
	ui.dispose()
