using UnityEngine;

namespace Y4NGZCompany.Escalations.Bundy.AI;

public class BundyAnimationEventForwarder : MonoBehaviour
{
    private BundyAIBase _ai;

    private BundyAIBase AI
    {
        get
        {
            if (_ai == null)
                _ai = GetComponentInParent<BundyAIBase>();

            return _ai;
        }
    }

    public void OnAttackImpact()
    {
        AI?.OnAttackImpact();
    }

    public void OnAttackRecover()
    {
        AI?.OnAttackRecover();
    }

    public void OnFinisherGrab()
    {
        AI?.OnFinisherGrab();
    }

    public void OnFinisherImpact()
    {
        AI?.OnFinisherImpact();
    }

    public void OnFinisherEnd()
    {
        AI?.OnFinisherEnd();
    }

    public void OnFootstep()
    {
        AI?.OnFootstep();
    }

    public void OnPullStartDone()
    {
        AI?.OnPullStartDone();
    }

    public void OnStaggerEnd()
    {
        AI?.OnStaggerEnd();
    }
}
