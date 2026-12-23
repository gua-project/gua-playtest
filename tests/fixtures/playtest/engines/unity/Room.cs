using System;
using Gua.Playtest.TestFixtures;
using UnityEngine;
using UnityEngine.Events;

public sealed class Room : MonoBehaviour, IFixtureScene
{
    private readonly UnityEvent shop = new UnityEvent();
    private Transform enemies;
    private Transform actor;
    private FixtureGame game;
    private bool spatial;
    private string label = "Buy";
    private const int Wall = 8;

    private void Start()
    {
        Application.runInBackground = true;
        Time.fixedDeltaTime = 1f / 60;
        game = new FixtureGame(this, "unity");
    }
    public void BuildCourse(bool useDepth)
    {
        spatial = useDepth;
        enemies = new GameObject("Enemies").transform;
        actor = new GameObject("Runner").transform;
        var wall = new GameObject("Wall") { layer = Wall };
        if (spatial)
        {
            wall.transform.position = new Vector3(2.75f, 0, 2);
            wall.AddComponent<BoxCollider>().size = new Vector3(0.5f, 4, 12);
            actor.gameObject.AddComponent<BoxCollider>().size = Vector3.one;
            Physics.SyncTransforms();
        }
        else
        {
            wall.transform.position = new Vector3(2.75f, 2, 0);
            wall.AddComponent<BoxCollider2D>().size = new Vector2(0.5f, 12);
            actor.gameObject.AddComponent<BoxCollider2D>().size = Vector2.one;
            Physics2D.SyncTransforms();
        }
    }

    private void OnGUI()
    {
        if (GUI.Button(new Rect(0, 0, 120, 50), label)) ClickShop();
    }
    public void ShowLoad(bool title) => label = title ? "Load shop" : "Buy";
    public void BindShop(Action purchase) => shop.AddListener(purchase.Invoke);
    public void ClickShop() => shop.Invoke();

    public void SpawnEnemies(int count)
    {
        while (enemies.childCount != 0)
        {
            var previous = enemies.GetChild(0);
            previous.SetParent(null);
            Destroy(previous.gameObject);
        }
        for (int i = 0; i < count; i++)
        {
            var enemy = new GameObject("Enemy" + i);
            enemy.transform.SetParent(enemies);
            enemy.transform.position = new Vector3(6, i * 2, 0);
        }
    }
    public int EnemyCount => enemies.childCount;
    public double X => actor.position.x;
    public double Forward => spatial ? actor.position.z : actor.position.y;
    public bool HitWall { get; private set; }
    public void Move(double right, double forward)
    {
        var start = actor.position;
        float distance = (float)right;
        if (spatial)
        {
            if (Physics.BoxCast(start, Vector3.one * 0.5f, Vector3.right, out var hit, Quaternion.identity, distance, 1 << Wall))
            {
                distance = hit.distance;
                HitWall = true;
            }
        }
        else
        {
            var hit = Physics2D.BoxCast(start, Vector2.one, 0, Vector2.right, distance, 1 << Wall);
            if (hit.collider != null)
            {
                distance = hit.distance;
                HitWall = true;
            }
        }
        actor.position = start + Vector3.right * distance + (spatial ? Vector3.forward : Vector3.up) * (float)forward;
    }
    private void FixedUpdate() => game?.FixedUpdate();
    private void OnDestroy() => game?.Dispose();
}
