extends Control

const Adapter := preload("res://addons/gua/gua_auto_adapter.gd")
var ui := Adapter.new()


func _ready() -> void:
	ui.attach(self)
	# The Planner checks the published catalog even when the only action is a UI click.
	if not ui.configure_game_input_actions("title", [], true):
		push_error("Could not publish the input catalog.")
		get_tree().quit(2)
		return
	ui.update("title")
	var port := OS.get_environment("GUA_BRIDGE_PORT").to_int()
	if port > 0 and OS.get_environment("GUA_OBSERVATION_PROFILE") == "player":
		if not ui.start_inspector_bridge(port):
			push_error("Could not start the Player bridge.")
			get_tree().quit(2)


func _on_start_pressed() -> void:
	$Start.hide()
	$Loading.show()
	print("Start pressed. Loading flight.")


func _process(_delta: float) -> void:
	ui.update("loading" if $Loading.visible else "title")


func _exit_tree() -> void:
	ui.dispose()
