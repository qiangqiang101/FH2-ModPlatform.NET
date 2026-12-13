using FH2ModPlatform;

namespace FH2;

public static unsafe partial class Player
{
    private static bool s_driveChecked, s_driveOff;

    /// <summary>
    /// Puts you in car <paramref name="carId"/> (a Data_Car id, as <see cref="CarCatalog"/> has them) where you are, as a
    /// bucket list challenge does: the screen fades, your car goes and that one comes, without it being added to your
    /// garage or anything saved. <see cref="DriveOwnCar"/> brings yours back. Game thread only; the swap itself happens
    /// at free roam's next update (while driving in free roam), and false if it can't be done (an unknown car, not
    /// prepared: Platform.NET prepares it for hosted mods and scripts, others call World.PrepareMapTravel in OnInit).
    /// </summary>
    /// <remarks>
    /// Go back to your own car before starting an event: the game's events take the car you're in (as Rivals' rental
    /// cars do).
    /// </remarks>
    public static bool DriveCar(int carId, int colour = 0)
    {
        Game.RequireGameThread("Player.DriveCar");
        if (CarCatalog.Get(carId) is null)   // the game doesn't check the id: an unknown one crashes it
        {
            Game.Log(ModPlatform.GameOwner, $"Player.DriveCar: no car {carId} in the game's catalogue");
            return false;
        }
        var b = Game.Base;
        var choice = Choice(b);
        if (choice == 0) return false;
        var vt = *(nint**)choice;
        ((delegate* unmanaged<nint, int, void>)vt[Addresses.ChoiceSetModelSlot])(choice, carId);
        ((delegate* unmanaged<nint, int, void>)vt[Addresses.ChoiceSetColourSlot])(choice, Math.Max(0, colour));
        return Commit(b, $"car {carId}");
    }

    /// <summary>Back in your own car (the garage's current one), as after a bucket list challenge. Game thread only.</summary>
    public static bool DriveOwnCar()
    {
        Game.RequireGameThread("Player.DriveOwnCar");
        var b = Game.Base;
        var choice = Choice(b);
        var garage = Profile.Garage;
        if (choice == 0 || garage == 0) return false;
        int id = ((delegate* unmanaged<nint, int>)(b + Addresses.GarageCurrentCarId.Offset))(garage);
        ((delegate* unmanaged<nint, nint, int, void>)(b + Addresses.ChoiceSetGarageCar.Offset))(choice, garage, id);
        return Commit(b, $"your own car (garage id {id})");
    }

    /// <summary>
    /// Loads your car again where you are (the game's car_reload flow): after <see cref="Garage.SetCurrent"/> or
    /// <see cref="Garage.Give"/>, to drive the new current car straight away. Any thread; at free roam's next update.
    /// </summary>
    public static bool ReloadCar() => World.QueueCarReload();

    // The local player's car choice (ForzaPlayerChoices), checked once against this game build.
    private static nint Choice(nint b)
    {
        if (!s_driveChecked)
        {
            s_driveChecked = true;
            if (Game.Mismatch(b, Addresses.DriveCar) is { } bad)
            {
                s_driveOff = true;
                Game.Log(ModPlatform.GameOwner, $"Player.DriveCar off: the game's code isn't as expected at {bad}");
            }
        }
        if (s_driveOff) return 0;
        var profile = Profile.Current;
        return profile == 0 ? 0 : Profile.VCall(profile, Addresses.PlayerCarSettingsSlot);
    }

    private static bool Commit(nint b, string what)
    {
        var manager = *(nint*)(b + Addresses.ProfileManagerGlobal);
        if (manager != 0) Profile.VCall(manager, Addresses.CommitChoicesSlot);
        bool queued = World.QueueCarReload();
        Game.Log(ModPlatform.GameOwner, queued ? $"Player.DriveCar: {what}, at free roam's next update" : $"Player.DriveCar: {what} chosen, but the car reload couldn't be started");
        return queued;
    }
}
