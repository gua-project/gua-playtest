using System;
using Godot;
using Gua.Playtest.TestFixtures;

public partial class Room : Node, IFixtureScene
{
    private const float Scale2D = 32;
    private readonly Button shop = new() { Text = "Buy", Name = "Purchase" };
    private readonly Node enemies = new() { Name = "Enemies" };
    private readonly CharacterBody2D actor = new() { Name = "Runner2D" };
    private readonly CharacterBody3D spatialActor = new() { Name = "Runner3D" };
    private bool spatial;
    private FixtureGame? game;

    public override void _Ready() => game = new FixtureGame(this, "godot");

    public void BuildCourse(bool useDepth)
    {
        spatial = useDepth;
        AddChild(shop);
        AddChild(enemies);
        if (spatial)
        {
            var wall = new StaticBody3D { Name = "Wall3D", Position = new(2.75f, 0, 2) };
            wall.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = new(0.5f, 4, 12) } });
            spatialActor.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = Vector3.One } });
            AddChild(wall);
            AddChild(spatialActor);
        }
        else
        {
            var wall = new StaticBody2D { Name = "Wall2D", Position = new Vector2(2.75f, 2) * Scale2D };
            wall.AddChild(new CollisionShape2D { Shape = new RectangleShape2D { Size = new Vector2(0.5f, 12) * Scale2D } });
            actor.AddChild(new CollisionShape2D { Shape = new RectangleShape2D { Size = Vector2.One * Scale2D } });
            AddChild(wall);
            AddChild(actor);
        }
    }

    public void BindShop(Action purchase) => shop.Pressed += purchase;
    public void ShowLoad(bool title) => shop.Text = title ? "Load shop" : "Buy";
    public void ClickShop() => shop.EmitSignal(BaseButton.SignalName.Pressed);
    public void SpawnEnemies(int count)
    {
        foreach (var child in enemies.GetChildren()) { enemies.RemoveChild(child); child.QueueFree(); }
        for (int i = 0; i < count; i++) enemies.AddChild(new Node2D { Name = "Enemy" + i, Position = new Vector2(6, i * 2) * Scale2D });
    }
    public int EnemyCount => enemies.GetChildCount();
    public double X => spatial ? spatialActor.Position.X : actor.Position.X / Scale2D;
    public double Forward => spatial ? spatialActor.Position.Z : actor.Position.Y / Scale2D;
    public bool HitWall { get; private set; }
    public void Move(double right, double forward)
    {
        if (spatial)
        {
            HitWall |= spatialActor.MoveAndCollide(new((float)right, 0, 0)) is not null;
            spatialActor.MoveAndCollide(new(0, 0, (float)forward));
        }
        else
        {
            HitWall |= actor.MoveAndCollide(new((float)right * Scale2D, 0)) is not null;
            actor.MoveAndCollide(new(0, (float)forward * Scale2D));
        }
    }

    public override void _PhysicsProcess(double delta) => game?.FixedUpdate();
    public override void _ExitTree() => game?.Dispose();
}
