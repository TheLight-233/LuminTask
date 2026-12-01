using UnityEngine;

// Player entry runs the same game logic as the performance fixture.
public sealed class BenchEntry : MonoBehaviour
{
    [SerializeField] private GameObject _actorTemplate;
    private Gameplay _game;
    private bool _waveStarted;

    private void Start()
    {
        _game = new Gameplay(8, transform, _actorTemplate);
    }

    private void Update() => _game.Tick();

    private void LateUpdate()
    {
        if (_waveStarted)
        {
            if (!_game.IsCompleted) return;
            _game.Consume();
        }
        _game.Start();
        _waveStarted = true;
    }
}
