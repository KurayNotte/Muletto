using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

/// <summary>
/// Controller per muletto: guida con WheelCollider (trazione anteriore, sterzo posteriore)
/// e movimento forche + inclinazione del montante.
///
/// Comandi (tastiera):
///   W / S      avanti / indietro
///   A / D      sterzo
///   Spazio     freno
///   R / F      forche su / giù
///   T / G      inclina montante avanti / indietro
///
/// Setup rapido: assegna le 4 MESH delle ruote, poi dal menu del componente (⋮)
/// scegli "1) Crea WheelCollider dalle mesh delle ruote".
/// </summary>
[RequireComponent(typeof(Rigidbody))]
public class ForkliftController : MonoBehaviour
{
    [Header("Mesh delle ruote (le ruote del tuo modello)")]
    public Transform frontLeftMesh;
    public Transform frontRightMesh;
    public Transform rearLeftMesh;
    public Transform rearRightMesh;
    [Tooltip("Correzione di rotazione se le ruote visive girano sull'asse sbagliato")]
    public Vector3 wheelMeshRotationOffset = Vector3.zero;

    [Header("WheelCollider (creati dal menu, o assegnati a mano)")]
    public WheelCollider frontLeft;
    public WheelCollider frontRight;
    public WheelCollider rearLeft;
    public WheelCollider rearRight;

    [Header("Guida")]
    public float motorTorque = 900f;        // Nm per ruota motrice
    public float brakeTorque = 3000f;       // Nm
    public float maxSpeedKmh = 14f;
    public float maxSteerAngle = 55f;
    public float steerSpeed = 90f;          // gradi/secondo
    public bool rearWheelSteering = true;
    public Vector3 centerOfMassOffset = new Vector3(0f, -0.3f, 0f);

    [Header("Sospensioni")]
    [Tooltip("Calcola molla/smorzatore dalla massa del Rigidbody all'avvio")]
    public bool autoTuneSuspension = true;
    public float suspensionDistance = 0.2f;
    [Range(0.2f, 1.5f), Tooltip("0.3 = molleggiato, 1 = molto smorzato (meno rimbalzo)")]
    public float suspensionDamping = 0.8f;

    [Header("Forche")]
    public Transform forkCarriage;          // oggetto che contiene le forche (e si muove su/giù)
    [Tooltip("Direzione di salita nello spazio LOCALE del carrello (cambia se sale nel verso sbagliato)")]
    public Vector3 forkAxis = Vector3.up;
    public float forkSpeed = 0.5f;          // m/s
    public float forkMin = 0f;              // spostamento minimo rispetto alla posizione iniziale
    public float forkMax = 1.5f;            // spostamento massimo (metri)

    [Header("Inclinazione montante (opzionale)")]
    public Transform mast;
    public Vector3 tiltAxis = Vector3.right;
    public float tiltSpeed = 15f;
    public float tiltMin = -5f;
    public float tiltMax = 10f;

    // Input
    float throttle, steerInput, forkInput, tiltInput;
    bool braking;

    // Stato
    Rigidbody rb;
    float currentSteer, forkOffset, tiltAngle;
    Vector3 forkBaseLocalPos;
    Quaternion mastBaseLocalRot;

    public float SpeedKmh
    {
        get
        {
            WheelCollider w = frontLeft != null ? frontLeft : rearLeft;
            if (w == null) return 0f;
            return w.rpm * 2f * Mathf.PI * w.radius / 60f * 3.6f;
        }
    }

    void Awake()
    {
        rb = GetComponent<Rigidbody>();
        rb.centerOfMass += centerOfMassOffset;
        rb.interpolation = RigidbodyInterpolation.Interpolate;   // movimento più fluido

        if (forkCarriage != null)
        {
            forkBaseLocalPos = forkCarriage.localPosition;

            // Un Rigidbody NON kinematic sulle forche le stacca dal muletto: lo rendiamo kinematic.
            foreach (Rigidbody frb in forkCarriage.GetComponentsInChildren<Rigidbody>())
            {
                if (frb == rb) continue;
                Debug.LogWarning("Le forche avevano un Rigidbody (" + frb.name + "): lo imposto kinematic. " +
                                 "Meglio rimuoverlo dal prefab.", frb);
                frb.isKinematic = true;
            }
        }
        if (mast != null) mastBaseLocalRot = mast.localRotation;

        if (frontLeft == null || frontRight == null || rearLeft == null || rearRight == null)
        {
            Debug.LogError("ForkliftController: mancano dei WheelCollider. " +
                           "Usa il menu del componente > '1) Crea WheelCollider dalle mesh delle ruote'.", this);
            return;
        }
        if (autoTuneSuspension) TuneSuspension();
    }

    /// <summary>Calcola molla e smorzatore in base alla massa reale del Rigidbody.</summary>
    void TuneSuspension()
    {
        float sprungMass = rb.mass / 4f;
        foreach (WheelCollider wc in new[] { frontLeft, frontRight, rearLeft, rearRight })
        {
            wc.suspensionDistance = suspensionDistance;
            JointSpring s = wc.suspensionSpring;
            s.targetPosition = 0.5f;
            // a riposo la molla si comprime di metà corsa e regge il peso
            s.spring = sprungMass * Physics.gravity.magnitude / (suspensionDistance * 0.5f);
            s.damper = 2f * suspensionDamping * Mathf.Sqrt(s.spring * sprungMass);
            wc.suspensionSpring = s;
            wc.center = new Vector3(wc.center.x, suspensionDistance * 0.5f, wc.center.z);
            wc.ConfigureVehicleSubsteps(5f, 30, 10);   // fisica più stabile
        }
    }

    void Update()
    {
        ReadInput();
        UpdateWheelMeshes();
    }

    void FixedUpdate()
    {
        if (frontLeft == null || frontRight == null || rearLeft == null || rearRight == null) return;
        Drive();
        MoveForks();
        TiltMast();
    }

    // ---------------------------------------------------------------- INPUT
    void ReadInput()
    {
#if ENABLE_INPUT_SYSTEM
        Keyboard k = Keyboard.current;
        if (k == null) return;
        throttle   = Axis(k.wKey, k.sKey);
        steerInput = Axis(k.dKey, k.aKey);
        forkInput  = Axis(k.rKey, k.fKey);
        tiltInput  = Axis(k.tKey, k.gKey);
        braking    = k.spaceKey.isPressed;
#else
        throttle   = Input.GetAxis("Vertical");
        steerInput = Input.GetAxis("Horizontal");
        forkInput  = (Input.GetKey(KeyCode.R) ? 1f : 0f) - (Input.GetKey(KeyCode.F) ? 1f : 0f);
        tiltInput  = (Input.GetKey(KeyCode.T) ? 1f : 0f) - (Input.GetKey(KeyCode.G) ? 1f : 0f);
        braking    = Input.GetKey(KeyCode.Space);
#endif
    }

#if ENABLE_INPUT_SYSTEM
    static float Axis(UnityEngine.InputSystem.Controls.KeyControl positive,
                      UnityEngine.InputSystem.Controls.KeyControl negative)
    {
        return (positive.isPressed ? 1f : 0f) - (negative.isPressed ? 1f : 0f);
    }
#endif

    // ---------------------------------------------------------------- GUIDA
    void Drive()
    {
        float targetSteer = steerInput * maxSteerAngle;
        currentSteer = Mathf.MoveTowards(currentSteer, targetSteer, steerSpeed * Time.fixedDeltaTime);

        // Con sterzo posteriore l'angolo va invertito per girare nel verso atteso
        float angle = rearWheelSteering ? -currentSteer : currentSteer;
        if (rearWheelSteering) { rearLeft.steerAngle = angle; rearRight.steerAngle = angle; }
        else                   { frontLeft.steerAngle = angle; frontRight.steerAngle = angle; }

        float speed = SpeedKmh;
        bool overSpeed = Mathf.Abs(speed) > maxSpeedKmh && Mathf.Sign(speed) == Mathf.Sign(throttle);
        float torque = (overSpeed || braking) ? 0f : throttle * motorTorque;
        frontLeft.motorTorque = torque;
        frontRight.motorTorque = torque;

        float brake = 0f;
        if (braking) brake = brakeTorque;
        else if (Mathf.Approximately(throttle, 0f)) brake = brakeTorque * 0.15f;
        else if (Mathf.Sign(throttle) != Mathf.Sign(speed) && Mathf.Abs(speed) > 1f)
            brake = brakeTorque * 0.5f;
        frontLeft.brakeTorque = brake;
        frontRight.brakeTorque = brake;
        rearLeft.brakeTorque = brake;
        rearRight.brakeTorque = brake;
    }

    // ---------------------------------------------------------------- FORCHE
    void MoveForks()
    {
        if (forkCarriage == null) return;

        forkOffset = Mathf.Clamp(forkOffset + forkInput * forkSpeed * Time.fixedDeltaTime, forkMin, forkMax);
        Vector3 local = forkBaseLocalPos + forkAxis.normalized * forkOffset;

        // Le forche restano figlie del muletto: si muovono solo in locale, quindi non possono staccarsi
        forkCarriage.localPosition = local;
    }

    void TiltMast()
    {
        if (mast == null || Mathf.Approximately(tiltInput, 0f)) return;
        tiltAngle = Mathf.Clamp(tiltAngle + tiltInput * tiltSpeed * Time.fixedDeltaTime, tiltMin, tiltMax);
        mast.localRotation = mastBaseLocalRot * Quaternion.AngleAxis(tiltAngle, tiltAxis.normalized);
    }

    // ---------------------------------------------------------------- VISIVO
    void UpdateWheelMeshes()
    {
        SyncWheel(frontLeft, frontLeftMesh);
        SyncWheel(frontRight, frontRightMesh);
        SyncWheel(rearLeft, rearLeftMesh);
        SyncWheel(rearRight, rearRightMesh);
    }

    void SyncWheel(WheelCollider col, Transform mesh)
    {
        if (col == null || mesh == null) return;
        col.GetWorldPose(out Vector3 pos, out Quaternion rot);
        mesh.SetPositionAndRotation(pos, rot * Quaternion.Euler(wheelMeshRotationOffset));
    }

    // ---------------------------------------------------------------- SETUP AUTOMATICO
    [ContextMenu("1) Crea WheelCollider dalle mesh delle ruote")]
    void CreateWheelColliders()
    {
        frontLeft  = MakeWheel(frontLeftMesh,  "WC_FrontLeft");
        frontRight = MakeWheel(frontRightMesh, "WC_FrontRight");
        rearLeft   = MakeWheel(rearLeftMesh,   "WC_RearLeft");
        rearRight  = MakeWheel(rearRightMesh,  "WC_RearRight");
#if UNITY_EDITOR
        UnityEditor.EditorUtility.SetDirty(this);
        UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(gameObject.scene);
#endif
        Debug.Log("WheelCollider creati. Controlla che siano centrati sulle ruote, poi salva la scena.", this);
    }

    WheelCollider MakeWheel(Transform mesh, string objName)
    {
        if (mesh == null) { Debug.LogWarning("Manca la mesh per " + objName, this); return null; }

        Renderer[] rends = mesh.GetComponentsInChildren<Renderer>();
        if (rends.Length == 0) { Debug.LogWarning(objName + ": la mesh non ha Renderer", this); return null; }

        Bounds b = rends[0].bounds;
        for (int i = 1; i < rends.Length; i++) b.Encapsulate(rends[i].bounds);

        Transform existing = transform.Find(objName);
        GameObject go = existing != null ? existing.gameObject : new GameObject(objName);
        go.transform.SetParent(transform, false);
        go.transform.SetPositionAndRotation(b.center, transform.rotation);

        WheelCollider wc = go.GetComponent<WheelCollider>();
        if (wc == null) wc = go.AddComponent<WheelCollider>();

        wc.radius = Mathf.Max(b.extents.y, 0.05f) / Mathf.Max(transform.lossyScale.y, 0.0001f);
        wc.mass = 30f;
        wc.suspensionDistance = 0.1f;
        wc.center = new Vector3(0f, wc.suspensionDistance * 0.5f, 0f);
        JointSpring s = wc.suspensionSpring;
        s.spring = 35000f;
        s.damper = 4500f;
        s.targetPosition = 0.5f;
        wc.suspensionSpring = s;
        return wc;
    }
}
